import type { Collaboration, Purpose } from "../shared/collaboration"

const LIFETIME = 300_000
const LEASE = 30_000
const validSecret = (value: unknown): value is string =>
  typeof value === "string" && /^[A-Za-z0-9_-]{43}$/.test(value)
const bytes = new TextEncoder()
async function hash(value: string) {
  return new Uint8Array(await crypto.subtle.digest("SHA-256", bytes.encode(value)))
}
function random() {
  return btoa(String.fromCharCode(...crypto.getRandomValues(new Uint8Array(32))))
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .slice(0, 43)
}

type Row = {
  id: string
  host: string
  session: string
  purpose: Purpose
  sender: string
  guest: string | null
  expires: number
  code: string | null
  hostOK: number
  guestOK: number
}

function view(row: Row): Collaboration {
  return {
    id: row.id,
    purpose: row.purpose,
    sender: row.sender,
    guest: row.guest,
    expires: row.expires,
    code: row.code,
    phase: !row.guest ? "open" : row.guestOK && row.hostOK ? "ready" : "checking",
    hostConfirmed: Boolean(row.hostOK),
    guestConfirmed: Boolean(row.guestOK),
  }
}

export class InviteError extends Error {
  constructor(
    message = "邀請已被使用、結束、過期或對方已離線。",
    readonly status = 410,
  ) {
    super(message)
  }
}

function alias(raw: unknown) {
  if (typeof raw !== "string" || !raw.trim() || raw.trim().length > 32 || /[\p{Cc}\p{Cf}]/u.test(raw))
    throw new InviteError("請填寫本次使用的稱呼與裝置別名，最多 32 個字。", 400)
  return raw.trim()
}

// Never insert guests into devices, issue a login cookie or broadcast to the private directory.
export class Invitations {
  constructor(
    private storage: DurableObjectStorage,
    private online: (id: string) => boolean,
    private clock: () => number = Date.now,
  ) {
    this.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS invitations (
        id TEXT PRIMARY KEY, host TEXT NOT NULL UNIQUE, session TEXT NOT NULL,
        purpose TEXT NOT NULL, sender TEXT NOT NULL, guest TEXT,
        invite BLOB UNIQUE, ticket BLOB UNIQUE, code TEXT,
        hostOK INTEGER NOT NULL DEFAULT 0, guestOK INTEGER NOT NULL DEFAULT 0,
        expires INTEGER NOT NULL, hostUntil INTEGER NOT NULL, guestUntil INTEGER NOT NULL
      )`)
  }

  disconnect(id: string) {
    this.storage.sql.exec("DELETE FROM invitations WHERE host=?", id)
  }

  prune(now: number) {
    this.storage.sql.exec(
      "DELETE FROM invitations WHERE expires<=? OR hostUntil<=? OR guestUntil<=?",
      now,
      now,
      now,
    )
  }

  async act(action: string, body: Record<string, unknown>, session: string | null) {
    const isGuest = action.startsWith("guest/")
    const initial = ["guest/preview", "guest/accept", "guest/decline"].includes(action)
    const secret = initial ? body.invite : body.ticket
    if (isGuest && (!validSecret(secret) || session !== null)) throw new InviteError()
    const lookup = isGuest ? await hash(secret as string) : null
    const issued = action === "create" || action === "guest/accept" ? random() : undefined
    const verifier = issued ? await hash(issued) : null

    // Recheck the active login after all asynchronous digest operations. The claim and
    // erasure of its invitation verifier happen together, before another guest can enter.
    return this.storage.transactionSync(() => {
      const sql = this.storage.sql
      const now = this.clock()
      this.prune(now)
      const until = now + LEASE
      const byId = (id: string) => sql.exec<Row>("SELECT * FROM invitations WHERE id=?", id).one()
      if (action === "create") {
        const host = sql
          .exec<{ id: string }>("SELECT id FROM devices WHERE session=? AND expires>?", session, now)
          .toArray()[0]
        if (!host || !this.online(host.id)) throw new InviteError("請先登入並保持即時同步。", 403)
        if (body.purpose !== "file" && body.purpose !== "assist")
          throw new InviteError("不支援此邀請用途。", 400)
        if (sql.exec("SELECT 1 FROM invitations WHERE host=?", host.id).toArray().length)
          throw new InviteError("這台裝置已有邀請，請先結束，或關閉後等 30 秒再試。", 409)
        const id = crypto.randomUUID()
        sql.exec(
          `INSERT INTO invitations (id,host,session,purpose,sender,invite,expires,hostUntil,guestUntil)
          VALUES(?,?,?,?,?,?,?,?,?)`,
          id,
          host.id,
          session,
          body.purpose,
          alias(body.name),
          verifier,
          now + LIFETIME,
          until,
          now + LIFETIME,
        )
        return { ...view(byId(id)), invite: issued }
      }
      const entry = isGuest
        ? sql
            .exec<Row>(
              initial
                ? "SELECT * FROM invitations WHERE invite=?"
                : "SELECT * FROM invitations WHERE ticket=?",
              lookup,
            )
            .toArray()[0]
        : sql
            .exec<Row>(
              "SELECT * FROM invitations WHERE id=? AND session=?",
              typeof body.id === "string" ? body.id : "",
              session,
            )
            .toArray()[0]
      if (
        !entry ||
        !this.online(entry.host) ||
        !sql
          .exec(
            "SELECT 1 FROM devices WHERE id=? AND session=? AND expires>?",
            entry.host,
            entry.session,
            now,
          )
          .toArray().length
      )
        throw new InviteError()
      const { id } = entry
      if (action === "guest/preview") return view(entry)
      if (["stop", "guest/stop", "guest/decline"].includes(action)) {
        sql.exec("DELETE FROM invitations WHERE id=?", id)
        return { ended: true }
      }
      if (action === "guest/accept") {
        if (entry.purpose !== body.purpose) throw new InviteError("邀請用途不符。", 409)
        const code = String(crypto.getRandomValues(new Uint32Array(1))[0] % 1000000).padStart(6, "0")
        sql.exec(
          "UPDATE invitations SET invite=NULL,guest=?,ticket=?,guestUntil=?,code=? WHERE id=?",
          alias(body.name),
          verifier,
          until,
          code,
          id,
        )
        return { ...view(byId(id)), ticket: issued }
      }
      const confirm = action === "guest/confirm" || action === "confirm"
      if (!confirm && action !== "status" && action !== "guest/status")
        throw new InviteError("不支援此操作。", 404)
      if (confirm && (!entry.code || entry.code !== body.code || body.purpose !== entry.purpose))
        throw new InviteError("請先核對本次用途與驗證碼。", 409)
      if (isGuest)
        sql.exec(
          "UPDATE invitations SET guestUntil=?,guestOK=? WHERE id=?",
          until,
          confirm ? 1 : entry.guestOK,
          id,
        )
      else
        sql.exec(
          "UPDATE invitations SET hostUntil=?,hostOK=? WHERE id=?",
          until,
          confirm ? 1 : entry.hostOK,
          id,
        )
      return view(byId(id))
    })
  }
}
