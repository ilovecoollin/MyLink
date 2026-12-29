// A desktop session binds two specific, already authenticated Windows sockets.
// Keep only routing metadata in the hibernation attachment. No screen or input
// data is written to the registry, nor is it broadcast to directory subscribers.
type Route = { id: string; peer: string; viewer: boolean; active: boolean; until: number }
export type DesktopLink = {
  id: string
  space: string
  expires: number
  sessionHash?: string
  deviceControl?: boolean
  desktop?: boolean
  account?: string
  lastRequest?: number
  route?: Route
}
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/
const key = /^[A-Za-z0-9+/]{122}==$/
const state = (ws: WebSocket): DesktopLink => ws.deserializeAttachment()
function send(ws: WebSocket, type: string, id: string, extra = {}) {
  if (ws.readyState === WebSocket.OPEN) ws.send("desk:" + JSON.stringify({ type, id, ...extra }))
}

export class DesktopRelay {
  constructor(private ctx: DurableObjectState, private account?: string) {}

  private sockets(id: string) {
    return this.ctx.getWebSockets("d:" + id).filter((w) => w.readyState === WebSocket.OPEN)
  }

  private eligible(link: DesktopLink) {
    return !!link.sessionHash && !!this.account && link.account === this.account &&
      (link.deviceControl || link.desktop)
  }

  private compatible(a: DesktopLink, b: DesktopLink) {
    // Keep the older email-only clients isolated from device-based offers.
    return a.space === b.space && !!a.deviceControl === !!b.deviceControl &&
      this.eligible(a) && this.eligible(b)
  }

  private other(link: DesktopLink) {
    const route = link.route!
    return this.sockets(route.peer).find((ws) => {
      const peer = state(ws)
      return this.compatible(link, peer) && peer.route?.id === route.id &&
        peer.route.peer === link.id && peer.route.viewer !== route.viewer
    })
  }

  stop(ws: WebSocket, reason = "ended") {
    const link = state(ws)
    if (!link.route) return
    const id = link.route.id
    const other = this.other(link)
    if (other) {
      const peer = state(other)
      delete peer.route
      other.serializeAttachment(peer)
      send(other, reason, id)
    }
    if (ws.readyState === WebSocket.OPEN) {
      delete link.route
      ws.serializeAttachment(link)
      send(ws, reason, id)
    }
  }

  expire(ws: WebSocket, now: number) {
    if ((state(ws).route?.until ?? Infinity) <= now) this.stop(ws, "expired")
  }

  message(ws: WebSocket, raw: string | ArrayBuffer) {
    const now = Date.now()
    this.expire(ws, now)
    const me = state(ws)
    if (!this.eligible(me) || me.expires <= now || ws.readyState !== WebSocket.OPEN)
      return ws.close(4001, "desktop unavailable")

    if (typeof raw !== "string") {
      const route = me.route
      if (!route?.active) return
      if (raw.byteLength < 61 || raw.byteLength > (route.viewer ? 4096 : 256 * 1024))
        return this.stop(ws)
      // Session id + sequence + encrypted payload + authentication tag.
      if (new TextDecoder().decode(raw.slice(0, 36)) !== route.id) return
      const peer = this.other(me)
      if (!peer || !state(peer).route?.active) return this.stop(ws)
      peer.send(raw)
      return
    }
    if (raw.length > 512) return ws.close(1008, "invalid signal")
    let msg
    try {
      msg = JSON.parse(raw.slice(5))
    } catch {
      return ws.close(1008, "invalid signal")
    }
    if (typeof msg?.id !== "string" || !uuid.test(msg.id)) return ws.close(1008, "bad id")
    const { id, peer, type } = msg
    if (type === "end" && me.route?.id === id) return this.stop(ws)
    if (typeof msg.key !== "string" || !key.test(msg.key)) return send(ws, "unavailable", id)
    if (type === "request") {
      if (typeof peer !== "string" || !uuid.test(peer) || peer === me.id ||
          now - (me.lastRequest ?? 0) < 3000) return send(ws, "unavailable", id)
      me.lastRequest = now
      ws.serializeAttachment(me)
      const source = this.sockets(me.id)
      const targets = this.sockets(peer)
      for (const s of [...source, ...targets]) this.expire(s, now)
      const target = targets.find((s) => {
        const p = state(s)
        return this.compatible(me, p) && p.expires > now
      })
      if (!target || [...source, ...targets].some((s) => !!state(s).route))
        return send(ws, "unavailable", id)
      const receiver = state(target)
      const until = Math.min(now + 45000, me.expires, receiver.expires)
      me.route = { id, peer, viewer: true, active: false, until }
      receiver.route = { id, peer: me.id, viewer: false, active: false, until }
      ws.serializeAttachment(me)
      target.serializeAttachment(receiver)
      send(target, "offer", id, { peer: me.id, key: msg.key })
      return
    }
    if (type !== "accept" || !me.route || me.route.id !== id || me.route.viewer || me.route.active)
      return send(ws, "unavailable", id)
    const target = this.other(me)
    if (!target) return this.stop(ws)
    const viewer = state(target)
    const until = Math.min(now + 30 * 60_000, me.expires, viewer.expires)
    me.route = { ...me.route, active: true, until }
    viewer.route = { ...viewer.route!, active: true, until }
    ws.serializeAttachment(me)
    target.serializeAttachment(viewer)
    send(target, "ready", id, { peer: me.id, key: msg.key })
    send(ws, "ready", id, { peer: viewer.id })
  }
}

// An existing deployment may have sessions from before sign-in provenance was
// recorded. The deployer can attest a list of already verified device IDs.
// Only the sessions that predate that attestation are eligible. No HTTP route
// accepts an attestation, and the authorization cannot survive session rotation.
export function upgradeDesktopSessions(
  sql: SqlStorage, instance: string, account: string, approval: string, now = Date.now(),
) {
  const [service, stamp, ...devices] = approval.split(",")
  const cutoff = Number(stamp)
  if (service !== instance || !Number.isSafeInteger(cutoff) || now < cutoff || now - cutoff > 600_000 ||
      !devices.length || devices.length > 64 || devices.some(id => !uuid.test(id))) return
  for (const id of devices) {
    sql.exec(
      `INSERT OR IGNORE INTO desktop_sessions(device,session,account)
       SELECT id,session,? FROM devices WHERE id=? AND session IS NOT NULL AND expires>? AND expires<=?`,
      account, id, now, cutoff + 7 * 86_400_000,
    )
  }
}
