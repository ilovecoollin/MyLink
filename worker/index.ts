import { DurableObject } from "cloudflare:workers"
import { DesktopRelay, upgradeDesktopSessions, type DesktopLink } from "./desktop"
import type { Session, Device } from "../shared/model"
import { Invitations, InviteError } from "./invites"
import { MailError, MailLogin, mailEnabled, type MailEnv } from "./mail"

// Optional, deployment-time only. No names or login credentials are embedded.
declare const MYLINK_APPROVED_DEVICES: string | undefined

interface Env extends MailEnv {
  REGISTRY: DurableObjectNamespace<Registry>
  AUTH_LIMIT: RateLimit
  LOCAL_DEMO?: string
  REGISTRATION_KEY?: string
  PERSONAL_INSTANCE?: string
  ACTIVATION_HASH?: string
}
type Input = Record<string, unknown>
type User = { id: string; space: string; owner: number; expires: number }
type Link = User & DesktopLink & { connected: number; kbps?: number; measured?: number; sessionHash?: string; canReportId?: boolean }
const DAY = 86_400_000
const PAIR_MS = 5 * 60_000
const IDLE_MS = 100_000
const AUTH_PATHS = new Set(["create", "login", "join"])
const enc = new TextEncoder()

class Invalid extends Error {
  constructor(
    message: string,
    readonly status = 400,
  ) {
    super(message)
  }
}
function json(body: unknown, status = 200) {
  return Response.json(body, {
    status,
    headers: { "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff" },
  })
}
function fail(message: string, status: number) {
  return json({ error: message }, status)
}
const token = () =>
  btoa(String.fromCharCode(...crypto.getRandomValues(new Uint8Array(32))))
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .replace(/=/g, "")
async function digest(text: string) {
  return btoa(String.fromCharCode(...new Uint8Array(await crypto.subtle.digest("SHA-256", enc.encode(text)))))
}
function label(raw: unknown) {
  if (typeof raw !== "string" || !raw.trim() || raw.trim().length > 32 || /[\p{Cc}\p{Cf}]/u.test(raw))
    throw new Invalid("請輸入 1 到 32 個字的名稱。")
  return raw.trim()
}
function local(env: Env, url: URL) {
  return env.LOCAL_DEMO === "yes" && ["127.0.0.1", "localhost"].includes(url.hostname)
}
function cookie(request: Request, key: string) {
  const prefix = new URL(request.url).protocol === "https:" ? "__Host-ml_" : "ml_"
  const name = prefix + key + "="
  return (
    request.headers
      .get("Cookie")
      ?.split(/;\s*/)
      .find((v) => v.startsWith(name))
      ?.slice(name.length) ?? ""
  )
}
function setCookie(res: Response, req: Request, key: string, value: string, days: number) {
  const secure = new URL(req.url).protocol === "https:"
  const name = (secure ? "__Host-ml_" : "ml_") + key
  res.headers.append(
    "Set-Cookie",
    `${name}=${value}; Path=/; Max-Age=${days * 86400}; HttpOnly; SameSite=Strict${secure ? "; Secure" : ""}`,
  )
}
async function input(request: Request): Promise<Input> {
  if (request.headers.get("content-type")?.split(";")[0] !== "application/json")
    throw new Invalid("請使用 JSON 格式。", 415)
  const reader = request.body?.getReader()
  if (!reader) throw new Invalid("缺少資料。")
  const decoder = new TextDecoder()
  let size = 0,
    body = ""
  for (;;) {
    const { value, done } = await reader.read()
    if (done) break
    size += value.byteLength
    if (size > 2048) {
      await reader.cancel()
      throw new Invalid("輸入資料過長。", 413)
    }
    body += decoder.decode(value, { stream: true })
  }
  const result = JSON.parse(body + decoder.decode())
  if (!result || typeof result !== "object" || Array.isArray(result)) throw new Invalid("資料格式錯誤。")
  return result
}

export default {
  async fetch(request, env): Promise<Response> {
    const url = new URL(request.url)
    const route = url.pathname.slice(5)
    if (!url.pathname.startsWith("/api/")) return fail("找不到頁面。", 404)
    const isLocal = local(env, url)
    if (url.protocol !== "https:" && !isLocal && url.hostname !== "127.0.0.1")
      return fail("請改用 HTTPS。", 403)
    const read = ["config", "me", "live", "speed"].includes(route)
    if (request.method !== (read ? "GET" : "POST")) return fail("方法不符。", 405)
    if ((!read || route === "live") && request.headers.get("Origin") !== url.origin)
      return fail("請從 MyLink 網站發出請求。", 403)
    if (route === "config" && !env.PERSONAL_INSTANCE)
      return json({
        local: isLocal,
        signedIn: Boolean(cookie(request, "session")),
        registration: isLocal || (env.REGISTRATION_KEY?.length ?? 0) >= 24,
      })
    if (route === "live" && request.headers.get("Upgrade")?.toLowerCase() !== "websocket")
      return fail("需要 WebSocket 連線。", 426)
    if (
      AUTH_PATHS.has(route) ||
      route.startsWith("email/") ||
      route === "speed" ||
      ["collab/create", "collab/guest/preview", "collab/guest/accept", "collab/guest/decline"].includes(route)
    ) {
      const key = request.headers.get("CF-Connecting-IP") ?? "local"
      const bucket = route === "email/finish" || route === "speed" ? route + ":" + key : key
      if (!(await env.AUTH_LIMIT.limit({ key: bucket })).success)
        return fail("嘗試次數過多，請稍後再試。", 429)
    }
    // One serialized directory for a single-school pilot. Scope every query by workspace.
    return env.REGISTRY.getByName("pilot").fetch(request)
  },
} satisfies ExportedHandler<Env>

export class Registry extends DurableObject<Env> {
  private sql = this.ctx.storage.sql
  private desktops = new DesktopRelay(this.ctx, this.env.LOGIN_EMAIL_HASH)
  private nameListeners = new Map<string, Set<() => void>>()
  private mail = new MailLogin(this.sql, this.env)
  private invites = new Invitations(this.ctx.storage, (id) =>
    this.ctx.getWebSockets("d:" + id).some((ws) => ws.readyState === WebSocket.OPEN),
  )

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env)
    this.sql.exec(`
      CREATE TABLE IF NOT EXISTS spaces (
        id TEXT PRIMARY KEY, name TEXT NOT NULL, login TEXT NOT NULL UNIQUE
      );
      CREATE TABLE IF NOT EXISTS devices (
        id TEXT PRIMARY KEY, space TEXT NOT NULL REFERENCES spaces(id), name TEXT NOT NULL,
        kind TEXT NOT NULL, browser TEXT NOT NULL, owner INTEGER NOT NULL, lastSeen INTEGER NOT NULL,
        session TEXT UNIQUE, expires INTEGER NOT NULL, UNIQUE(space, browser)
      );
      CREATE TABLE IF NOT EXISTS desktop_sessions (
        device TEXT PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE, session TEXT NOT NULL, account TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS device_numbers (
        device TEXT PRIMARY KEY REFERENCES devices(id) ON DELETE CASCADE, number TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS pairs (
        space TEXT PRIMARY KEY REFERENCES spaces(id), code TEXT NOT NULL UNIQUE, expires INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS name_revisions (
        space TEXT PRIMARY KEY REFERENCES spaces(id), revision INTEGER NOT NULL
      );
    `)
    if (typeof MYLINK_APPROVED_DEVICES === "string" && mailEnabled(env)) {
      this.ctx.storage.transactionSync(() => upgradeDesktopSessions(
        this.sql, env.PERSONAL_INSTANCE!, env.LOGIN_EMAIL_HASH!, MYLINK_APPROVED_DEVICES,
      ))
    }
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"))
  }

  async fetch(request: Request): Promise<Response> {
    try {
      const url = new URL(request.url)
      const action = url.pathname.slice(5)
      const body = request.method === "POST" ? await input(request) : {}
      if (action === "config" && this.env.PERSONAL_INSTANCE) {
        return json({
          product: "mylink-personal",
          protocol: 1,
          collaboration: 1,
          emailLogin: mailEnabled(this.env),
          quality: 1,
          liveRename: true,
          nameEvents: true,
          desktop: 1,
          desktopIdle: 1,
          deviceControl: 1,
          deviceNumbers: 1,
          instance: this.env.PERSONAL_INSTANCE,
          local: false,
          signedIn: Boolean(cookie(request, "session")),
          registration: Boolean(this.env.ACTIVATION_HASH) && !this.hasOwner(),
        })
      }
      if (AUTH_PATHS.has(action)) return await this.signIn(action, body, request)
      if (action.startsWith("email/")) {
        if (
          !mailEnabled(this.env) ||
          body.instance !== this.env.PERSONAL_INSTANCE ||
          (url.host !== this.env.LOGIN_HOST && url.hostname !== "127.0.0.1")
        )
          return fail("此服務尚未設定 Email 登入。", 409)
        const op = action.slice(6)
        if (op === "start") {
          const owner = this.sql.exec<{ id: string }>("SELECT id FROM spaces LIMIT 2").toArray()
          if (owner.length !== 1) return fail("請先在第一台電腦完成首次啟用。", 409)
          const result = await this.mail.start(
            body.email,
            owner[0].id,
            label(body.name),
            body.kind === "laptop" ? "laptop" : "desktop",
            body.desktop === true,
          )
          const alarm = await this.ctx.storage.getAlarm()
          if (!alarm) await this.ctx.storage.setAlarm(Date.now() + 60_000)
          return json(result)
        }
        const result = await this.mail.act(op, body.token)
        if ("claimant" in result) {
          if (!result.approved) return json({ pending: true })
          return await this.signIn("email", result, request, result)
        }
        return json(result)
      }
      if (action.startsWith("collab/")) {
        if (!this.env.PERSONAL_INSTANCE || body.instance !== this.env.PERSONAL_INSTANCE)
          return fail("服務識別碼不符或服務尚未更新。", 409)
        const operation = action.slice("collab/".length)
        const guest = operation.startsWith("guest/")
        if (guest && (request.headers.has("Cookie") || request.headers.has("Authorization")))
          return fail("訪客請求不能使用私人登入資料。", 403)
        const auth = guest ? null : await digest(cookie(request, "session"))
        return json(await this.invites.act(operation, body, auth))
      }

      // Bind the Windows connection to the existing device as well as its live login.
      // Resolve both credentials before the SQL check so logout cannot race the upgrade.
      const device = action === "live" && !!this.env.PERSONAL_INSTANCE &&
        request.headers.get("X-MyLink-Device") === this.env.PERSONAL_INSTANCE
      const browser = device ? cookie(request, "browser") : ""
      const [hash, browserHash] = await Promise.all([
        digest(cookie(request, "session")), browser ? digest(browser) : undefined,
      ])
      const me = this.sql
        .exec<User>(
          "SELECT id,space,owner,expires FROM devices WHERE session=? AND expires>?",
          hash,
          Date.now(),
        )
        .toArray()[0]
      if (!me) return fail("登入已失效，請重新登入。", 401)
      switch (action) {
        case "speed":
          return new Response(crypto.getRandomValues(new Uint8Array(65536)), {
            headers: {
              "Cache-Control": "private, no-store, no-transform",
              "Content-Type": "application/octet-stream",
            },
          })
        case "me":
          return json(this.snapshot(me))
        case "name-events":
          return await this.nameEvents(me, hash, body, request.signal)
        case "live": {
          if (device && (!browserHash || !this.sql.exec(
            "SELECT 1 FROM devices WHERE id=? AND browser=? AND session=?", me.id, browserHash, hash,
          ).toArray().length)) return fail("裝置與登入資料不符。", 403)
          return this.open(me, hash, device, !device && !!this.env.PERSONAL_INSTANCE &&
            request.headers.get("X-MyLink-Desktop") === this.env.PERSONAL_INSTANCE)
        }
        case "logout": {
          this.sql.exec("DELETE FROM device_numbers WHERE device=?", me.id)
          this.sql.exec("UPDATE devices SET session=NULL, expires=0,lastSeen=? WHERE id=?", Date.now(), me.id)
          this.sql.exec("DELETE FROM desktop_sessions WHERE device=?", me.id)
          if (me.owner) this.sql.exec("DELETE FROM pairs WHERE space=?", me.space)
          this.disconnect(me.id)
          this.publish(me.space)
          const res = json({ ok: true })
          setCookie(res, request, "session", "", 0)
          return res
        }
        case "rename": {
          this.sql.exec("UPDATE devices SET name=? WHERE id=?", label(body.name), me.id)
          this.namesChanged(me.space)
          return json(this.snapshot(me))
        }
        case "pair": {
          if (!me.owner) return fail("僅限管理者新增裝置。", 403)
          const alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
          const code = Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => alphabet[b & 31]).join(
            "",
          )
          const expires = Date.now() + PAIR_MS
          const hashed = await digest(code)
          // Recheck authorization after the async operation, before writing.
          if (
            !this.sql
              .exec("SELECT 1 FROM devices WHERE owner=1 AND session=? AND expires>?", hash, Date.now())
              .toArray().length
          )
            return fail("請重新登入。", 401)
          this.sql.exec(
            "INSERT OR REPLACE INTO pairs(space,code,expires) VALUES(?,?,?)",
            me.space,
            hashed,
            expires,
          )
          return json({ code, expires })
        }
        case "cancel-pair": {
          if (!me.owner) return fail("僅限管理者取消配對。", 403)
          this.sql.exec("DELETE FROM pairs WHERE space=?", me.space)
          return json({ ok: true })
        }
        case "remove": {
          if (!me.owner || body.id === me.id || typeof body.id !== "string")
            return fail("無法移除此裝置。", 403)
          if (!this.sql.exec("DELETE FROM devices WHERE id=? AND space=?", body.id, me.space).rowsWritten)
            return fail("找不到裝置。", 404)
          this.sql.exec("DELETE FROM pairs WHERE space=?", me.space)
          this.mail.clear()
          this.disconnect(body.id)
          this.namesChanged(me.space)
          return json(this.snapshot(me))
        }
        default:
          return fail("找不到操作。", 404)
      }
    } catch (e) {
      if (e instanceof Invalid || e instanceof InviteError || e instanceof MailError)
        return fail(e.message, e.status)
      if (e instanceof SyntaxError) return fail("資料格式錯誤。", 400)
      throw e
    }
  }

  private hasOwner() {
    return this.sql.exec("SELECT 1 FROM spaces LIMIT 1").toArray().length > 0
  }

  private async signIn(
    action: string,
    body: Input,
    request: Request,
    email?: Parameters<MailLogin["consume"]>[0],
  ) {
    const deviceName = label(body.name)
    const workspace = action === "create" ? label(body.workspace) : ""
    const kind = body.kind === "laptop" ? "laptop" : "desktop"
    const browser = cookie(request, "browser") || token()
    const session = token()
    const key = action === "create" ? "ml1_" + token() : String(body.key ?? "").trim()
    const code = String(body.code ?? "")
      .toUpperCase()
      .replace(/[\s-]/g, "")
    if (action === "create" && this.env.PERSONAL_INSTANCE) {
      const expected = this.env.ACTIVATION_HASH
      if (!expected || !/^[a-f0-9]{64}$/.test(expected)) return fail("尚未設定個人版啟用碼。", 403)
      const hash = await crypto.subtle.digest("SHA-256", enc.encode(String(body.invite ?? "").trim()))
      const actual = Array.from(new Uint8Array(hash), (b) => b.toString(16).padStart(2, "0")).join("")
      if (!crypto.subtle.timingSafeEqual(enc.encode(actual), enc.encode(expected)))
        return fail("啟用碼不正確，請核對部署精靈顯示的啟用碼。", 403)
    } else if (action === "create" && !local(this.env, new URL(request.url))) {
      const secret = this.env.REGISTRATION_KEY
      if (!secret || secret.length < 24) return fail("尚未開放建立帳號。", 403)
      const actual = await crypto.subtle.digest("SHA-256", enc.encode(String(body.invite ?? "").trim()))
      const expected = await crypto.subtle.digest("SHA-256", enc.encode(secret))
      if (!crypto.subtle.timingSafeEqual(actual, expected)) return fail("註冊密鑰不正確。", 403)
    }
    const [browserHash, sessionHash, loginHash, codeHash] = await Promise.all(
      [browser, session, key, code].map(digest),
    )
    const now = Date.now()
    // All lookups, one-time code consumption and session issuance are synchronous and atomic.
    const me = this.ctx.storage.transactionSync(() => {
      let space: string
      if (action === "create") {
        // A valid bootstrap code must never create two owners, even with concurrent requests.
        if (this.env.PERSONAL_INSTANCE && this.hasOwner())
          throw new Invalid("這台服務已啟用。請使用管理者金鑰登入或配對裝置。", 409)
        space = crypto.randomUUID()
        this.sql.exec("INSERT INTO spaces VALUES (?,?,?)", space, workspace, loginHash)
      } else if (email) {
        space = this.mail.consume(email)
      } else if (action === "login") {
        const row = this.sql
          .exec<{ id: string }>("SELECT id FROM spaces WHERE login=?", loginHash)
          .toArray()[0]
        if (!row) throw new Invalid("登入金鑰不正確。", 401)
        space = row.id
      } else {
        const row = this.sql
          .exec<{ space: string }>("SELECT space FROM pairs WHERE code=? AND expires>?", codeHash, now)
          .toArray()[0]
        if (!row) throw new Invalid("配對碼錯誤、已使用或已過期。", 401)
        space = row.space
        this.sql.exec("DELETE FROM pairs WHERE space=?", space)
      }
      const existing = this.sql
        .exec<{ id: string; owner: number }>(
          "SELECT id,owner FROM devices WHERE space=? AND browser=?",
          space,
          browserHash,
        )
        .toArray()[0]
      const id = existing?.id ?? crypto.randomUUID()
      const owner = email ? (existing?.owner ?? 0) : Number(action !== "join")
      const expires = now + 7 * DAY
      this.sql.exec(
        `INSERT INTO devices (id,space,name,kind,browser,owner,lastSeen,session,expires)
        VALUES (?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET
        name=excluded.name,kind=excluded.kind,owner=excluded.owner,lastSeen=excluded.lastSeen,
        session=excluded.session,expires=excluded.expires`,
        id,
        space,
        deviceName,
        kind,
        browserHash,
        owner,
        now,
        sessionHash,
        expires,
      )
      this.sql.exec("DELETE FROM desktop_sessions WHERE device=?", id)
      const firstDevice = action === "create" && body.desktop === true
      if (mailEnabled(this.env) && (firstDevice || (email?.desktop && email.account === this.env.LOGIN_EMAIL_HASH)))
        this.sql.exec("INSERT INTO desktop_sessions VALUES(?,?,?)", id, sessionHash, this.env.LOGIN_EMAIL_HASH!)
      return { id, space, owner, expires }
    })
    this.disconnect(me.id)
    this.namesChanged(me.space)
    const res = json({ ...this.snapshot(me), loginKey: action === "create" ? key : undefined })
    setCookie(res, request, "session", session, 7)
    setCookie(res, request, "browser", browser, 365)
    return res
  }

  private disconnect(id: string) {
    this.invites.disconnect(id)
    for (const ws of this.ctx.getWebSockets("d:" + id)) {
      this.desktops.stop(ws)
      ws.close(4001, "signed out")
    }
  }

  private revision(space: string) {
    return (
      this.sql
        .exec<{ revision: number }>("SELECT revision FROM name_revisions WHERE space=?", space)
        .toArray()[0]?.revision ?? 0
    )
  }

  private namesChanged(space: string) {
    this.sql.exec(
      "INSERT INTO name_revisions VALUES(?,1) ON CONFLICT(space) DO UPDATE SET revision=revision+1",
      space,
    )
    // Wake each subscribed HTTP request independently of the WebSocket broadcast.
    for (const wake of this.nameListeners.get(space) ?? []) wake()
    this.publish(space)
  }

  private async nameEvents(me: User, hash: string, body: Input, signal: AbortSignal) {
    if (
      !this.env.PERSONAL_INSTANCE ||
      body.instance !== this.env.PERSONAL_INSTANCE ||
      typeof body.after !== "number" ||
      !Number.isSafeInteger(body.after) ||
      body.after < 0
    )
      return fail("無法核對裝置清單版本。", 400)
    // The revision check and subscription are synchronous, so even a change
    // between two subscriptions (or a Worker restart) is delivered immediately.
    if (this.revision(me.space) === body.after) {
      const listeners = this.nameListeners.get(me.space) ?? new Set<() => void>()
      if (listeners.size >= 64) return fail("同步連線過多。", 429)
      this.nameListeners.set(me.space, listeners)
      await new Promise<void>((resolve) => {
        const wake = () => {
          clearTimeout(timer)
          signal.removeEventListener("abort", wake)
          listeners.delete(wake)
          if (!listeners.size) this.nameListeners.delete(me.space)
          resolve()
        }
        const timer = setTimeout(wake, 25000)
        listeners.add(wake)
        signal.addEventListener("abort", wake, { once: true })
        if (signal.aborted) wake()
      })
    }
    // A member may have been removed, signed out or replaced while waiting.
    if (
      !this.sql
        .exec(
          "SELECT 1 FROM devices WHERE id=? AND space=? AND session=? AND expires>?",
          me.id,
          me.space,
          hash,
          Date.now(),
        )
        .toArray().length
    )
      return fail("登入已失效，請重新登入。", 401)
    return json(this.revision(me.space) === body.after ? [] : this.snapshot(me).devices)
  }

  private snapshot(me: User): Session {
    const space = this.sql
      .exec<{ name: string; revision: number }>(
        "SELECT name,COALESCE(revision,0) AS revision FROM spaces LEFT JOIN name_revisions ON space=id WHERE id=?",
        me.space,
      )
      .one()
    const peers = this.ctx.getWebSockets("s:" + me.space).filter((w) => w.readyState === WebSocket.OPEN)
    const online = new Map(
      peers.map((w) => {
        const link = w.deserializeAttachment() as Link
        return [link.id, link]
      }),
    )
    const rows = this.sql
      .exec<{ id: string; name: string; kind: Device["kind"]; owner: number; lastSeen: number; enrolled: number; number: string | null }>(
        `SELECT d.id,d.name,d.kind,d.owner,d.lastSeen,n.number,EXISTS(
           SELECT 1 FROM desktop_sessions g WHERE g.device=d.id AND g.session=d.session
           AND g.account=? AND d.expires>?
         ) AS enrolled FROM devices d LEFT JOIN device_numbers n ON n.device=d.id WHERE d.space=? ORDER BY d.rowid`,
        this.env.LOGIN_EMAIL_HASH ?? "", Date.now(),
        me.space,
      )
      .toArray()
    return {
      workspace: space.name,
      current: me.id,
      owner: Boolean(me.owner),
      devices: rows.map(({enrolled, number, ...row}) => {
        const link = online.get(row.id)
        return {
          ...row,
          assistId: number ?? undefined,
          nameRevision: space.revision,
          owner: Boolean(row.owner),
          online: !!link,
          desktopEnrolled: !!enrolled,
          desktop: !!link?.desktop,
          deviceControl: !!link?.deviceControl,
          kbps: link?.measured && Date.now() - link.measured < 420_000 ? link.kbps : undefined,
        }
      }),
    }
  }

  private publish(space: string) {
    const sockets = this.ctx.getWebSockets("s:" + space).filter((w) => w.readyState === WebSocket.OPEN)
    if (!sockets.length) return
    const { devices } = this.snapshot(sockets[0].deserializeAttachment() as Link)
    const update = JSON.stringify(devices)
    for (const ws of sockets) {
      try {
        ws.send(update)
      } catch {
        ws.close(1011, "send failed")
      }
    }
  }
  private open(me: User, sessionHash: string, deviceControl: boolean, desktop: boolean) {
    const { 0: client, 1: server } = new WebSocketPair()
    this.ctx.acceptWebSocket(server, ["s:" + me.space, "d:" + me.id])
    const account = (desktop || deviceControl) && mailEnabled(this.env) && this.sql.exec(
      "SELECT 1 FROM desktop_sessions WHERE device=? AND session=? AND account=?",
      me.id, sessionHash, this.env.LOGIN_EMAIL_HASH!,
    ).toArray().length ? this.env.LOGIN_EMAIL_HASH : undefined
    server.serializeAttachment({
      ...me, connected: Date.now(), sessionHash, account,
      canReportId: deviceControl,
      deviceControl: deviceControl && !!account, desktop: desktop && !!account,
    })
    if (this.ctx.getWebSockets().length === 1)
      this.ctx.waitUntil(this.ctx.storage.setAlarm(Date.now() + 60_000))
    this.publish(me.space)
    return new Response(null, { status: 101, webSocket: client })
  }
  webSocketMessage(ws: WebSocket, message: string | ArrayBuffer) {
    if (typeof message !== "string" || message.startsWith("desk:"))
      return this.desktops.message(ws, message)
    // Display metadata only. The device and workspace come from this socket's
    // authenticated browser + session. Never route or authorize by this number.
    if (message.startsWith("device-id:")) {
      const link = ws.deserializeAttachment() as Link
      if (!link.canReportId || !link.sessionHash || !/^device-id:[1-9][0-9]{8}$/.test(message))
        return ws.close(1008, "invalid device id")
      if (!this.sql.exec("SELECT 1 FROM devices WHERE id=? AND space=? AND session=? AND expires>?",
        link.id, link.space, link.sessionHash, Date.now()).toArray().length)
        return ws.close(4001, "signed out")
      link.canReportId = false
      ws.serializeAttachment(link)
      const changed = this.sql.exec(
        `INSERT INTO device_numbers(device,number) VALUES(?,?)
         ON CONFLICT(device) DO UPDATE SET number=excluded.number WHERE number<>excluded.number`,
        link.id, message.slice(10),
      )
      if (changed.rowsWritten) this.publish(link.space)
      return
    }
    // Only the authenticated socket's own device may be renamed. Recheck the exact
    // session on write, including after hibernation, sign-out or re-registration.
    if (typeof message === "string" && message.startsWith("rename:")) {
      const link = ws.deserializeAttachment() as Link
      const instance = this.env.PERSONAL_INSTANCE
      const prefix = "rename:" + instance + ":"
      if (
        !instance ||
        !link.sessionHash ||
        !message.startsWith(prefix) ||
        message.length > prefix.length + 32
      )
        return ws.close(1008, "invalid rename")
      let name: string
      try {
        name = label(message.slice(prefix.length))
      } catch {
        return ws.close(1008, "invalid name")
      }
      const result = this.sql.exec(
        "UPDATE devices SET name=? WHERE id=? AND space=? AND session=? AND expires>?",
        name,
        link.id,
        link.space,
        link.sessionHash,
        Date.now(),
      )
      if (!result.rowsWritten) return ws.close(4001, "signed out")
      this.namesChanged(link.space)
      return
    }
    if (typeof message === "string" && /^speed:[0-9]{1,6}$/.test(message)) {
      const link = ws.deserializeAttachment() as Link
      const now = Date.now()
      if (link.expires <= now || now - (link.measured ?? 0) < 30_000) return
      link.kbps = Number(message.slice(6))
      link.measured = now
      ws.serializeAttachment(link)
      this.publish(link.space)
      return
    }
    ws.close(1008, "unsupported message")
  }
  webSocketClose(ws: WebSocket, code: number) {
    if (ws.readyState === WebSocket.CLOSING && code !== 1006) ws.close(1000)
    this.offline(ws)
  }
  webSocketError(ws: WebSocket) {
    ws.close(1011, "connection error")
    this.offline(ws)
  }
  private offline(ws: WebSocket) {
    this.desktops.stop(ws)
    const me = ws.deserializeAttachment() as Link
    if (
      this.ctx
        .getWebSockets("d:" + me.id)
        .some((other) => other !== ws && other.readyState === WebSocket.OPEN)
    )
      return
    this.invites.disconnect(me.id)
    this.sql.exec("UPDATE devices SET lastSeen=? WHERE id=?", Date.now(), me.id)
    this.publish(me.space)
  }
  alarm() {
    const now = Date.now()
    this.invites.prune(now)
    this.mail.prune(now)
    for (const ws of this.ctx.getWebSockets()) {
      this.desktops.expire(ws, now)
      const me = ws.deserializeAttachment() as Link
      const last = this.ctx.getWebSocketAutoResponseTimestamp(ws)?.getTime() ?? me.connected
      if (me.expires <= now || now - last > IDLE_MS) {
        ws.close(me.expires <= now ? 4001 : 4000, "expired")
        this.offline(ws)
      }
    }
    if (
      this.ctx.getWebSockets().length ||
      this.sql.exec("SELECT 1 FROM email_requests LIMIT 1").toArray().length
    )
      return this.ctx.storage.setAlarm(now + 60_000)
  }
}
