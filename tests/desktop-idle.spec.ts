import { expect, test } from "@playwright/test"
import { DesktopRelay, type DesktopLink } from "../worker/desktop"

const minute = 60_000
const start = 1_800_000_000_000
const id = crypto.randomUUID()
const key = "A".repeat(122) + "=="

function socket(expires: number) {
  let link: DesktopLink = {
    id: crypto.randomUUID(), account: "account", space: "home", sessionHash: "session",
    deviceControl: true, expires,
  }
  const messages: any[] = []
  const ws = {
    readyState: WebSocket.OPEN,
    serializeAttachment(value: DesktopLink) { link = structuredClone(value) },
    deserializeAttachment() { return structuredClone(link) },
    send(value: string | ArrayBuffer) {
      if (typeof value === "string") messages.push(JSON.parse(value.slice(5)))
    },
  } as unknown as WebSocket
  return { ws, messages, device: link.id, route: () => link.route }
}

function pair(idleMinutes?: unknown, expiry = 7 * 1440, accept = true) {
  const host = socket(start + 7 * 1440 * minute)
  const viewer = socket(start + expiry * minute)
  const ctx = {
    getWebSockets(tag: string) {
      return [host, viewer].filter(s => tag === "d:" + s.device).map(s => s.ws)
    },
  } as unknown as DurableObjectState
  const relay = new DesktopRelay(ctx, "account")
  const signal = (ws: WebSocket, time: number, msg: object) =>
    relay.message(ws, "desk:" + JSON.stringify({ id, ...msg }), start + time)
  signal(viewer.ws, 0, { type: "request", peer: host.device, key })
  if (accept) signal(host.ws, 0, { type: "accept", key, idleMinutes })
  function outcome(reason: string) {
    for (const side of [host, viewer]) {
      expect(side.route()).toBeUndefined()
      expect(side.messages.at(-1)).toMatchObject({ id, type: reason })
    }
  }
  return { host, viewer, relay, signal, outcome }
}

test("直連和中繼的被控端活動可續時，停止後從最後一次活動起算", () => {
  for (const minutes of [1, 30, 47, 1440]) {
    const { host, viewer, relay, signal, outcome } = pair(minutes)
    expect(host.messages.at(-1)).toMatchObject({ type: "ready", idleMinutes: minutes })
    expect(viewer.messages.at(-1)).toMatchObject({ type: "ready", idleMinutes: minutes })
    const interval = Math.min(29, minutes / 2) * minute
    let elapsed = 0
    while (elapsed < 3 * 60 * minute) {
      elapsed += interval
      signal(host.ws, elapsed, { type: "activity", ageMs: 3000 })
    }
    const last = elapsed - 3000 + minutes * minute
    for (const side of [host, viewer]) expect(side.route()?.idleUntil).toBe(start + last)
    relay.expire(host.ws, start + last - 1)
    expect(viewer.route()?.active).toBe(true)
    relay.expire(viewer.ws, start + last)
    outcome("idle")
  }
})

test("一般封包、主控端、錯誤連線與遲到活動無法延長閒置期限", () => {
  const { host, viewer, relay, signal, outcome } = pair(30)
  const near = 30 * minute - 1
  const frame = new Uint8Array(80)
  frame.set(new TextEncoder().encode(id))
  for (const side of [host, viewer]) relay.message(side.ws, frame.buffer, start + near)
  signal(viewer.ws, near, { type: "activity", ageMs: 0 })
  signal(host.ws, near, { type: "activity", id: crypto.randomUUID(), ageMs: 0 })
  for (const ageMs of [-1, "0", null, 30001, 1.5]) signal(host.ws, near, { type: "activity", ageMs })
  signal(host.ws, near + 1, { type: "activity", ageMs: 0 })
  outcome("idle")
})

test("永不閒置斷線仍受登入期限、手動停止和邀請期限限制", () => {
  for (const minutes of [0, 30]) {
    const { host, viewer, relay, signal, outcome } = pair(minutes, 90)
    if (minutes) for (const time of [25, 50, 75]) signal(host.ws, time * minute, { type: "activity", ageMs: 0 })
    relay.expire(host.ws, start + 90 * minute - 1)
    expect(viewer.route()?.active).toBe(true)
    relay.expire(host.ws, start + 90 * minute)
    outcome("expired")
  }
  const stop = pair(0)
  stop.signal(stop.host.ws, 3 * 1440 * minute, { type: "end" })
  stop.outcome("ended")
  const offer = pair(0, 90, false)
  offer.signal(offer.host.ws, 44_000, { type: "activity", ageMs: 0 })
  offer.relay.expire(offer.viewer.ws, start + 45_000)
  offer.outcome("expired")
})

test("舊版被控端保留原限制，錯誤設定不視為永不斷線", () => {
  const old = pair()
  old.signal(old.host.ws, 29 * minute, { type: "activity", ageMs: 0 })
  old.relay.expire(old.host.ws, start + 30 * minute)
  old.outcome("expired")
  for (const invalid of [null, false, "0", 1441, -1, 1.5]) pair(invalid).outcome("unavailable")
})
