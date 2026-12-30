import { DurableObject } from "cloudflare:workers"

// Separate namespace and credential from Personal. No directory/list or public
// lookup endpoint. Only the host can grant a manual or password session.
interface Env {
  HUB: DurableObjectNamespace<AssistHub>
  CONNECT_LIMIT: RateLimit
  ASK_LIMIT: RateLimit
}
const code = /^[1-9][0-9]{8}$/
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/
const publicKey = /^[a-zA-Z0-9+/]{122}==$/
const idle = 30 * 60_000
type Route = {
  id: string
  ticket: string
  peer: string
  viewer: boolean
  active: boolean
  expires: number
  auth?: "offered" | "challenged" | "answered" | "granted"
}
type Link = {
  number: string
  connected: number
  access?: boolean
  lastOffer?: number
  asking?: string
  route?: Route
  draining?: { id: string; until: number }
}
const state = (ws: WebSocket): Link => ws.deserializeAttachment()
function send(ws: WebSocket, data: object) {
  if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(data))
}
const reject = (status: number) => new Response(null, { status })
export default {
  async fetch(req, env) {
    const url = new URL(req.url)
    if (url.protocol !== "https:" && url.hostname !== "127.0.0.1") return reject(403)
    if (req.method !== "GET" || url.search) return reject(400)
    if (url.pathname === "/health") return Response.json({ service: "MyLink Assist", protocol: 1 })
    if (url.pathname !== "/v1/live" || req.headers.get("Upgrade")?.toLowerCase() !== "websocket")
      return reject(404)
    // Only native clients. Never forward cookies, browser origins, or the
    // installation secret into the durable object, URLs, attachments or logs.
    const bearer = req.headers.get("Authorization")
    if (
      req.headers.has("Origin") ||
      req.headers.has("Cookie") ||
      !bearer ||
      !/^Bearer [0-9A-F]{64}$/.test(bearer)
    )
      return reject(403)
    if (!(await env.CONNECT_LIMIT.limit({ key: req.headers.get("CF-Connecting-IP") ?? "local" })).success)
      return reject(429)
    const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(bearer))
    const headers = new Headers(req.headers)
    headers.delete("Authorization")
    headers.set(
      "X-Installation",
      [...new Uint8Array(hash)].map((b) => b.toString(16).padStart(2, "0")).join(""),
    )
    return env.HUB.getByName("school-v1").fetch(new Request(req, { headers }))
  },
} satisfies ExportedHandler<Env>

export class AssistHub extends DurableObject<Env> {
  private sql = this.ctx.storage.sql
  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env)
    this.sql.exec("CREATE TABLE IF NOT EXISTS devices (token TEXT PRIMARY KEY, number TEXT NOT NULL UNIQUE)")
    this.sql.exec("CREATE TABLE IF NOT EXISTS quota (id INTEGER PRIMARY KEY, day INTEGER, issued INTEGER)")
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"))
  }

  private number(token: string) {
    const existing = this.sql
      .exec<{ number: string }>("SELECT number FROM devices WHERE token=?", token)
      .toArray()[0]
    if (existing) return existing.number
    // Leave capacity for existing clients even during a registration burst.
    const day = Math.floor(Date.now() / 86_400_000)
    const count =
      this.sql.exec<{ issued: number }>("SELECT issued FROM quota WHERE id=1 AND day=?", day).toArray()[0]
        ?.issued ?? 0
    if (count >= 2000) return
    for (let i = 0; i < 20; i++) {
      const value = crypto.getRandomValues(new Uint32Array(1))[0]
      if (value >= 3_600_000_000) continue
      const number = String(100_000_000 + (value % 900_000_000))
      if (!this.sql.exec("INSERT OR IGNORE INTO devices VALUES(?,?)", token, number).rowsWritten) continue
      this.sql.exec("INSERT OR REPLACE INTO quota VALUES(1,?,?)", day, count + 1)
      return number
    }
  }
  fetch(req: Request) {
    const token = req.headers.get("X-Installation") ?? ""
    if (!/^[0-9a-f]{64}$/.test(token)) return reject(403)
    const number = this.ctx.storage.transactionSync(() => this.number(token))
    if (!number) return reject(429)
    const old = this.find(number)
    if (old) {
      this.end(old)
      old.close(4001, "reconnected")
    }
    const [client, ws] = Object.values(new WebSocketPair())
    this.ctx.acceptWebSocket(ws, [number])
    const access = req.headers.get("X-MyLink-Access") === "srp1"
    ws.serializeAttachment({ number, connected: Date.now(), access })
    send(ws, { type: "hello", number, access })
    return new Response(null, { status: 101, webSocket: client })
  }
  private find(number: string) {
    return this.ctx.getWebSockets(number).find((w) => w.readyState === WebSocket.OPEN)
  }
  private peer(me: Link) {
    if (!me.route) return
    const ws = this.find(me.route.peer)
    if (!ws) return
    const r = state(ws).route
    if (
      r &&
      r.peer === me.number &&
      r.ticket === me.route.ticket &&
      r.id === me.route.id &&
      r.viewer !== me.route.viewer &&
      r.auth === me.route.auth &&
      r.active === me.route.active
    )
      return ws
  }
  private end(ws: WebSocket, type = "ended") {
    const me = state(ws)
    if (!me?.route) return
    const { id, active } = me.route
    const peer = this.peer(me)
    // The other socket may still have encrypted frames in flight. Remember
    // only the revoked ID, never its peer or ticket, across hibernation.
    if (active) me.draining = { id, until: Date.now() + 10000 }
    delete me.route
    ws.serializeAttachment(me)
    if (peer) {
      const other = state(peer)
      if (active) other.draining = me.draining
      delete other.route
      peer.serializeAttachment(other)
      send(peer, { type, id })
    }
    send(ws, { type, id })
  }
  private expire(ws: WebSocket) {
    const route = state(ws).route
    if (route && Date.now() >= route.expires) this.end(ws, route.active ? "idle" : "expired")
  }
  private invalid(ws: WebSocket) {
    this.end(ws)
    ws.close(1008, "invalid message")
  }
  async webSocketMessage(ws: WebSocket, raw: string | ArrayBuffer) {
    if (ws.readyState !== WebSocket.OPEN) return
    this.expire(ws)
    const me = state(ws)
    const r = me.route
    if (typeof raw !== "string") {
      if (raw.byteLength < 61 || raw.byteLength > 256 * 1024) return this.invalid(ws)
      const session = new TextDecoder().decode(raw.slice(0, 36))
      if (me.draining?.id === session && Date.now() < me.draining.until) return
      if (!r?.active || session !== r.id || (r.viewer && raw.byteLength > 4096)) return this.invalid(ws)
      const peer = this.peer(me)
      if (!peer) return this.end(ws)
      peer.send(raw)
      return
    }
    if (raw.length > 1024) return this.invalid(ws)
    let data
    try {
      data = JSON.parse(raw)
    } catch {
      return this.invalid(ws)
    }
    if (!data || typeof data.id !== "string" || !guid.test(data.id)) return this.invalid(ws)
    const { id, type, peer, key } = data
    if (type === "end") {
      if (me.asking === id) {
        delete me.asking
        ws.serializeAttachment(me)
      }
      if (r?.id === id) this.end(ws)
      return
    }
    if (type === "activity") {
      if (
        !r ||
        r.id !== id ||
        r.viewer ||
        !r.active ||
        !Number.isInteger(data.ageMs) ||
        data.ageMs < 0 ||
        data.ageMs > 30000
      )
        return
      const other = this.peer(me)
      if (!other) return this.end(ws)
      const link = state(other)
      const next = Date.now() - data.ageMs + idle
      if (next > r.expires) {
        link.route!.expires = r.expires = next
        other.serializeAttachment(link)
        ws.serializeAttachment(me)
      }
      return
    }
    // Relay only one SRP challenge and one response. No verifier, password,
    // evidence or public value is retained in durable storage or attachments.
    const evidence = (s: unknown) => typeof s === "string" && /^[A-Za-z0-9+/]{43}=$/.test(s)
    if (type === "challenge" || type === "proof") {
      if (!r || r.id !== id || r.active) return
      const challenge = type === "challenge"
      if (
        typeof data.exchange !== "string" ||
        !/^[A-Za-z0-9+/]{512}$/.test(data.exchange) ||
        (challenge
          ? r.viewer || r.auth !== "offered" || !evidence(data.salt) || data.ticket !== r.ticket
          : !r.viewer || r.auth !== "challenged" || !evidence(data.proof))
      )
        return this.invalid(ws)
      const other = this.peer(me)
      if (!other) return this.end(ws)
      const link = state(other)
      link.route!.auth = r.auth = challenge ? "challenged" : "answered"
      ws.serializeAttachment(me)
      other.serializeAttachment(link)
      send(
        other,
        challenge
          ? { type, id, exchange: data.exchange, salt: data.salt }
          : { type, id, exchange: data.exchange, proof: data.proof },
      )
      return
    }
    if (typeof key !== "string" || !publicKey.test(key)) return this.invalid(ws)
    if (type === "request" || type === "access") {
      const password = type === "access"
      const refuse = () => send(ws, { type: "unavailable", id })
      if (r || me.asking || typeof peer !== "string" || !code.test(peer) || peer === me.number)
        return refuse()
      me.asking = id
      ws.serializeAttachment(me)
      const allowed = await this.env.ASK_LIMIT.limit({ key: me.number }).then(
        (result) => result.success,
        () => false,
      )
      // A cancel or reconnect may have run during rate limiting. Re-read both
      // endpoints before reserving either one.
      if (ws.readyState !== WebSocket.OPEN || state(ws).asking !== id) return
      delete me.asking
      ws.serializeAttachment(me)
      if (!allowed) return refuse()
      const other = this.find(peer)
      if (!other) return refuse()
      this.expire(other)
      const dest = state(other)
      const now = Date.now()
      const last = this.ctx.getWebSocketAutoResponseTimestamp(other)?.getTime() ?? dest.connected
      if (
        dest.asking ||
        dest.route ||
        (password && (!me.access || !dest.access)) ||
        now - last > 135000 ||
        now - (dest.lastOffer ?? 0) < 3500 ||
        [me, dest].some((link) => link.draining && link.draining.id === id && link.draining.until > now)
      )
        return refuse()
      const base = {
        id,
        ticket: crypto.randomUUID(),
        active: false,
        expires: now + 45000,
        auth: password ? ("offered" as const) : undefined,
      }
      const source = state(ws)
      source.route = { ...base, viewer: true, peer }
      dest.route = { ...base, viewer: false, peer: me.number }
      dest.lastOffer = now
      ws.serializeAttachment(source)
      other.serializeAttachment(dest)
      send(other, { type: password ? "accessOffer" : "offer", id, peer: me.number, key, ticket: base.ticket })
      return
    }
    if (
      !r ||
      r.id !== id ||
      r.viewer ||
      r.active ||
      r.ticket !== data.ticket ||
      (r.auth
        ? type !== "grant" || r.auth !== "answered" || !evidence(data.proof) || data.control !== true
        : type !== "accept" || typeof data.control !== "boolean")
    )
      return this.invalid(ws)
    const other = this.peer(me)
    if (!other) return this.end(ws)
    const link = state(other)
    const ready = r.auth ? "accessReady" : "ready"
    if (r.auth) link.route!.auth = r.auth = "granted"
    r.active = link.route!.active = true
    r.expires = link.route!.expires = Date.now() + idle
    ws.serializeAttachment(me)
    other.serializeAttachment(link)
    send(ws, { type: ready, id, peer: r.peer, control: data.control })
    send(other, {
      type: ready,
      id,
      peer: me.number,
      key,
      control: data.control,
      proof: r.auth ? data.proof : undefined,
    })
  }
  webSocketClose(ws: WebSocket, code: number) {
    this.end(ws)
    if (ws.readyState === WebSocket.CLOSING && code !== 1006) ws.close(1000)
  }
  webSocketError(ws: WebSocket) {
    this.end(ws)
  }
}
