export interface MailEnv {
  PERSONAL_INSTANCE?: string
  LOGIN_HOST?: string
  LOGIN_EMAIL_HASH?: string
  OWNER_MAIL?: SendEmail
}

export class MailError extends Error {
  constructor(
    message: string,
    readonly status = 400,
  ) {
    super(message)
  }
}

type Pending = {
  claimant: string
  proof: string
  account: string
  space: string
  name: string
  kind: string
  expires: number
  approved: number
  desktop: number
}

const encoder = new TextEncoder()
const secret = () =>
  btoa(String.fromCharCode(...crypto.getRandomValues(new Uint8Array(32))))
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .replace(/=/g, "")
async function hash(value: string) {
  const data = await crypto.subtle.digest("SHA-256", encoder.encode(value))
  return Array.from(new Uint8Array(data), (b) => b.toString(16).padStart(2, "0")).join("")
}
function expired(): never {
  throw new MailError("連結已過期、遭拒絕或已使用，請在新電腦重新登入。", 410)
}
export function mailEnabled(env: MailEnv) {
  return !!(
    env.PERSONAL_INSTANCE &&
    env.OWNER_MAIL &&
    env.LOGIN_HOST &&
    /^[a-z0-9-]+\.[a-z0-9-]+\.workers\.dev$/.test(env.LOGIN_HOST) &&
    /^[0-9a-f]{64}$/.test(env.LOGIN_EMAIL_HASH ?? "")
  )
}

// The inbox can approve a specific request, but only the original client can
// exchange its independent claim for a session. Neither secret is stored in SQL.
export class MailLogin {
  constructor(
    private sql: SqlStorage,
    private env: MailEnv,
  ) {
    sql.exec(
      "CREATE TABLE IF NOT EXISTS email_requests (claimant TEXT PRIMARY KEY,proof TEXT UNIQUE,account TEXT,space TEXT,name TEXT,kind TEXT,expires INTEGER,approved INTEGER)",
    )
    if (!sql.exec<{ name: string }>("PRAGMA table_info(email_requests)").toArray().some(c => c.name === "desktop"))
      sql.exec("ALTER TABLE email_requests ADD COLUMN desktop INTEGER NOT NULL DEFAULT 0")
    sql.exec(
      "CREATE TABLE IF NOT EXISTS email_limit (slot INTEGER PRIMARY KEY, start INTEGER, sent INTEGER, last INTEGER)",
    )
  }
  async start(email: unknown, space: string, name: string, kind: string, desktop: boolean) {
    const { PERSONAL_INSTANCE, LOGIN_HOST, LOGIN_EMAIL_HASH, OWNER_MAIL } = this.env
    if (!mailEnabled(this.env)) throw new MailError("此服務尚未設定 Email 登入。", 503)
    const to = typeof email === "string" ? email.trim().toLowerCase() : ""
    const account = await hash(PERSONAL_INSTANCE + ":" + to)
    if (
      to.length > 254 ||
      !/^[^\s@<>]+@[^\s@<>]+\.[^\s@<>]+$/.test(to) ||
      !crypto.subtle.timingSafeEqual(encoder.encode(account), encoder.encode(LOGIN_EMAIL_HASH!))
    )
      throw new MailError("請使用部署時登入 Cloudflare 的 Email。", 403)
    const claim = secret(),
      approval = secret()
    const [claimant, proof] = await Promise.all([hash(claim), hash(approval)])
    const now = Date.now(),
      expires = now + 600_000
    this.sql.exec("DELETE FROM email_requests WHERE expires<=?", now)
    const quota = this.sql
      .exec<{ start: number; sent: number; last: number }>("SELECT * FROM email_limit WHERE slot=1")
      .toArray()[0]
    if (quota && (now - quota.last < 60_000 || (now - quota.start < 3600_000 && quota.sent >= 8)))
      throw new MailError("登入信已寄出或嘗試次數過多，請稍後再試。", 429)
    const reuse = quota && now - quota.start < 3600_000
    this.sql.exec(
      "INSERT OR REPLACE INTO email_limit VALUES(1,?,?,?)",
      reuse ? quota.start : now,
      reuse ? quota.sent + 1 : 1,
      now,
    )
    this.sql.exec(
      "INSERT INTO email_requests VALUES(?,?,?,?,?,?,?,0,?)",
      claimant,
      proof,
      account,
      space,
      name,
      kind,
      expires,
      Number(desktop),
    )
    const url = "https://" + LOGIN_HOST + "/#approve=" + approval
    try {
      await OWNER_MAIL!.send({
        from: "mylink@" + LOGIN_HOST!.split(".").slice(1).join("."),
        to,
        subject: "確認你的 MyLink 裝置登入",
        text: [
          "請在 10 分鐘內開啟以下連結，核對電腦名稱並確認登入。",
          "",
          ...(desktop ? ["核准後，這台電腦與同一信箱驗證的 Windows 電腦可互相查看桌面及操作鍵盤、滑鼠，連線時不再詢問。", ""] : []),
          url,
          "",
          "只有你正在新增自己的電腦時才請核准。若沒有提出要求，請忽略這封信，切勿轉寄連結。",
        ].join("\n"),
      })
    } catch (error) {
      this.sql.exec("DELETE FROM email_requests WHERE claimant=?", claimant)
      // Cloudflare error messages can contain personal data. Return only a
      // bounded provider code and an instruction, never the provider's message.
      const raw = (error as { code?: unknown })?.code
      const code =
        typeof raw === "string" && /^E_[A-Z_]{1,48}$/.test(raw)
          ? raw
          : error instanceof TypeError
            ? "E_FORMAT"
            : "E_UNAVAILABLE"
      const reason = /^E_RECIPIENT_(NOT_ALLOWED|PLAN_RESTRICTED)$/.test(code)
        ? "請在部署用的 Cloudflare 帳號驗證收件地址。"
        : /^E_(RATE|DAILY)_LIMIT/.test(code)
          ? "已達 Cloudflare 寄信上限，請稍後重試。"
          : "請檢查 Cloudflare 寄信設定，或使用備用配對。"
      throw new MailError("寄信失敗（" + code + "）。" + reason, 503)
    }
    return { claim, expires }
  }
  async act(action: string, value: unknown) {
    if (!mailEnabled(this.env) || typeof value !== "string" || !/^[A-Za-z0-9_-]{43}$/.test(value))
      return expired()
    const claimant = action === "finish" || action === "cancel"
    const key = await hash(value)
    const row = this.sql
      .exec<Pending>(
        "SELECT * FROM email_requests WHERE " +
          (claimant ? "claimant" : "proof") +
          "=? AND expires>? AND account=?",
        key,
        Date.now(),
        this.env.LOGIN_EMAIL_HASH!,
      )
      .toArray()[0]
    if (!row) return expired()
    if (action === "finish") return row
    if (action === "cancel") {
      this.sql.exec("DELETE FROM email_requests WHERE claimant=?", key)
      return { ok: true }
    }
    if (row.approved) return expired()
    if (action === "preview") return { name: row.name, kind: row.kind, expires: row.expires, desktop: !!row.desktop }
    if (action === "approve") this.sql.exec("UPDATE email_requests SET approved=1 WHERE proof=?", key)
    else if (action === "reject") this.sql.exec("DELETE FROM email_requests WHERE proof=?", key)
    else return expired()
    return { ok: true }
  }
  consume(row: Pending) {
    if (
      !this.sql.exec(
        "DELETE FROM email_requests WHERE claimant=? AND approved=1 AND expires>? AND account=?",
        row.claimant,
        Date.now(),
        this.env.LOGIN_EMAIL_HASH!,
      ).rowsWritten
    )
      expired()
    return row.space
  }
  clear() {
    this.sql.exec("DELETE FROM email_requests")
  }
  prune(now: number) {
    this.sql.exec("DELETE FROM email_requests WHERE expires<=?", now)
  }
}
