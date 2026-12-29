import type { Device } from "../shared/model"

export class ApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
  ) {
    super(message)
  }
}
export async function api<T>(path: string, data?: object): Promise<T> {
  const res = await fetch("/api/" + path, {
    method: data ? "POST" : "GET",
    headers: data ? { "Content-Type": "application/json" } : {},
    body: data ? JSON.stringify(data) : undefined,
    cache: "no-store",
    signal: AbortSignal.timeout(12_000),
  })
  const result = await res.json().catch(() => null)
  if (!res.ok || !result) throw new ApiError(result?.error ?? "服務暫時無法使用。", res.status)
  return result
}

export function watchDevices(
  update: (list: Device[]) => void,
  lost: () => void,
  expired: () => void,
  measure = false,
) {
  let socket: WebSocket | undefined
  let heartbeat: number | undefined
  let retry: number | undefined
  let stopped = false,
    delay = 1000,
    lastReply = 0
  function listen() {
    if (stopped) return
    const ws = new WebSocket(new URL("/api/live", location.href).href.replace(/^http/, "ws"))
    socket = ws
    let ticks = 0
    async function sample() {
      const start = performance.now()
      let kbps = 0
      try {
        const result = await fetch("/api/speed", { cache: "no-store", signal: AbortSignal.timeout(8000) })
        if (!result.ok || (await result.arrayBuffer()).byteLength !== 65536) return
        kbps = Math.min(999999, Math.round((65536 * 8) / Math.max(1, performance.now() - start)))
      } catch {
        /* A timed-out connection should be shown in yellow. */
      }
      if (!stopped && socket === ws && ws.readyState === WebSocket.OPEN) ws.send("speed:" + kbps)
    }
    ws.onopen = () => {
      if (measure) void sample()
      lastReply = Date.now()
      heartbeat = window.setInterval(() => {
        if (Date.now() - lastReply > 80_000) ws.close(4000)
        else if (ws.readyState === WebSocket.OPEN) {
          ws.send("ping")
          if (measure && ++ticks % 12 === 0) void sample()
        }
      }, 25_000)
    }
    ws.onmessage = (e) => {
      lastReply = Date.now()
      if (e.data === "pong") return
      delay = 1000
      update(JSON.parse(e.data))
    }
    ws.onclose = async (e) => {
      window.clearInterval(heartbeat)
      if (stopped) return
      lost()
      if (e.code === 4001) return expired()
      try {
        await api("me")
      } catch (err) {
        if (!stopped && err instanceof ApiError && err.status === 401) return expired()
      }
      if (!stopped) retry = window.setTimeout(listen, delay + Math.random() * 500)
      delay = Math.min(30_000, delay * 2)
    }
  }
  listen()
  return () => {
    stopped = true
    window.clearInterval(heartbeat)
    window.clearTimeout(retry)
    socket?.close(1000)
  }
}
