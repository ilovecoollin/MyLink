import { Miniflare, convertV4MiniflareOptions } from "miniflare"
import { WebSocket } from "ws"
import { randomBytes, randomUUID, generateKeyPairSync } from "node:crypto"
import { once } from "node:events"
import { readFileSync } from "node:fs"
import { spawn } from "node:child_process"
import { setTimeout as wait } from "node:timers/promises"
import assert from "node:assert/strict"

const config = JSON.parse(readFileSync("wrangler.assist.jsonc", "utf8"))
const mf = new Miniflare(
  convertV4MiniflareOptions({
    workers: [
      {
        name: "mylink-assist",
        modules: true,
        scriptPath: ".wrangler/assist-build/assist.js",
        compatibilityDate: config.compatibility_date,
        durableObjects: { HUB: { className: "AssistHub", useSQLite: true } },
        ratelimits: Object.fromEntries(config.ratelimits.map(({ name, ...value }) => [name, value])),
      },
    ],
  }),
)
const clients = []
const auth = () => "Bearer " + randomBytes(32).toString("hex").toUpperCase()
const key = generateKeyPairSync("ec", { namedCurve: "prime256v1" })
  .publicKey.export({ type: "spki", format: "der" })
  .toString("base64")
try {
  const uri = new URL("/v1/live", await mf.ready)
  uri.protocol = "ws:"
  for (const headers of [
    {},
    { Authorization: auth(), Origin: "https://example.invalid" },
    { Cookie: "session=other", Authorization: auth() },
  ]) {
    const ws = new WebSocket(uri, { headers })
    ws.on("error", () => {})
    assert.equal((await once(ws, "unexpected-response"))[1].statusCode, 403)
    ws.terminate()
  }
  async function open(Authorization = auth(), access = false) {
    const ws = new WebSocket(uri, {
      headers: { Authorization, ...(access ? { "X-MyLink-Access": "srp1" } : {}) },
    })
    clients.push(ws)
    const queue = []
    ws.on("message", (bytes, binary) =>
      queue.push(binary ? bytes : bytes.toString() === "pong" ? "pong" : JSON.parse(bytes.toString())),
    )
    const receive = async (type) => {
      for (let i = 0; !queue.length && i < 500; i++) await wait(10)
      const data = queue.shift()
      if (type) assert.equal(data?.type, type)
      return data
    }
    const hello = await receive("hello")
    assert.match(hello.number, /^[1-9]\d{8}$/)
    return { ws, receive, queue, number: hello.number, send: (obj) => ws.send(JSON.stringify(obj)) }
  }
  const secret = auth()
  const a = await open(secret)
  a.ws.close()
  await once(a.ws, "close")
  const b = await open(secret)
  assert.equal(b.number, a.number)
  const c = await open()
  assert.notEqual(c.number, b.number)
  const ask = (from, to, id = randomUUID()) => {
    from.send({ type: "request", peer: to.number, id, key })
    return id
  }
  ask(b, b)
  await b.receive("unavailable")
  const id = ask(b, c)
  const offer = await c.receive("offer")
  assert.equal(offer.peer, b.number)
  b.send({ type: "end", id })
  await c.receive("ended")
  await b.receive("ended")
  const d = await open()
  const second = ask(b, d)
  const req = await d.receive("offer")
  const e = await open()
  ask(e, d)
  await e.receive("unavailable")
  d.send({ type: "accept", id: second, key, ticket: offer.ticket, control: true })
  await b.receive("ended")
  assert.notEqual(req.ticket, offer.ticket)
  const f = await open()
  const premature = ask(b, f)
  await f.receive("offer")
  b.ws.send(Buffer.from(premature + " ".repeat(32)))
  await f.receive("ended")
  assert.equal(f.queue.length, 0)
  const g = await open()
  const third = ask(e, g)
  const good = await g.receive("offer")
  g.send({ type: "accept", id: third, key, ticket: good.ticket, control: false })
  assert.equal((await e.receive("ready")).control, false)
  await g.receive("ready")
  const pkt = Buffer.from(third + " ".repeat(32))
  g.ws.send(pkt)
  assert.deepEqual(await e.receive(), pkt)
  e.ws.close()
  await g.receive("ended")
  // A frame already in flight when the viewer exits must not be delivered
  // after teardown, nor should it disconnect the host from the directory.
  const h = await open()
  const fourth = ask(g, h)
  await h.receive("offer")
  g.ws.send(pkt)
  g.ws.send("ping")
  assert.equal(await g.receive(), "pong")
  g.send({ type: "end", id: fourth })
  await h.receive("ended")
  await g.receive("ended")
  console.log("PASS late relay packet discarded without losing the next request")
  const viewer = await open(auth(), true)
  viewer.send({ type: "access", id: randomUUID(), peer: h.number, key })
  await viewer.receive("unavailable")
  assert.equal(h.queue.length, 0)
  const host = await open(auth(), true)
  const accessId = randomUUID()
  viewer.send({ type: "access", id: accessId, peer: host.number, key })
  const request = await host.receive("accessOffer")
  host.send({ type: "accept", id: accessId, ticket: request.ticket, control: true, key })
  await viewer.receive("ended")
  const host2 = await open(auth(), true)
  const next = randomUUID()
  viewer.send({ type: "access", id: next, peer: host2.number, key })
  const authRequest = await host2.receive("accessOffer")
  const exchange = randomBytes(384).toString("base64")
  const salt = randomBytes(32).toString("base64")
  host2.send({ type: "challenge", id: next, ticket: authRequest.ticket, salt, exchange })
  const challenge = await viewer.receive("challenge")
  assert.equal(challenge.ticket, undefined)
  assert.equal(challenge.salt, salt)
  viewer.ws.send(Buffer.from(next + " ".repeat(32)))
  await host2.receive("ended")
  assert.equal(host2.queue.length, 0)
  console.log("PASS password mode cannot silently downgrade or send frames before host verification")
  console.log(
    "PASS identity, origin and cookie isolation, self/busy, cancel, stale approval, pre-consent data blocked, relay and disconnect",
  )
  if (process.argv.includes("--windows")) {
    const child = spawn(
      "windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.exe",
      ["--assist", uri.toString()],
      { stdio: "inherit", windowsHide: true, timeout: 180000 },
    )
    assert.equal((await once(child, "exit"))[0], 0)
  }
  if (process.argv.includes("--load")) {
    const set = []
    for (let i = 0; i < 25; i++) set.push(...(await Promise.all(Array.from({ length: 20 }, () => open()))))
    assert.equal(new Set(set.map((x) => x.number)).size, 500)
    for (const x of set) x.ws.send("ping")
    for (const x of set) assert.equal(await x.receive(), "pong")
    console.log("PASS 500 distinct simultaneous local idle devices and heartbeats")
  }
} finally {
  for (const ws of clients) ws.terminate()
  await mf.dispose()
}
