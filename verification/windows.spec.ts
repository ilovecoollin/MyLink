import { expect, test } from "@playwright/test"
import { createServer } from "node:http"
import { execFile } from "node:child_process"
import { promisify } from "node:util"
import { once } from "node:events"
import { randomUUID } from "node:crypto"
import { WebSocketServer } from "ws"

test("登入啟動捷徑、通知區待命與還原視窗", async () => {
  const { stdout } = await promisify(execFile)(
    "dotnet",
    ["windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll", "--startup"],
    { timeout: 25000, windowsHide: true },
  )
  console.log(stdout)
})

test("分享權限、信任清單、連線歷程及清除密碼", async () => {
  const { stdout } = await promisify(execFile)(
    "dotnet",
    ["windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll", "--security"],
    { timeout: 25000, windowsHide: true },
  )
  console.log(stdout)
})

test("我的最愛、分組管理、篩選與舊版紀錄相容", async () => {
  const { stdout } = await promisify(execFile)(
    "dotnet",
    ["windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll", "--groups"],
    { timeout: 25000, windowsHide: true },
  )
  console.log(stdout)
})

test("IP 直連可在離線時驗證密碼、重連及撤銷", async () => {
  test.setTimeout(120_000)
  const { stdout } = await promisify(execFile)(
    "dotnet",
    ["windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll", "--ip"],
    { timeout: 110_000, windowsHide: true },
  )
  console.log(stdout)
})

test("接收端漏收 WebSocket 改名廣播時能立即補上，舊封包不會覆蓋新名稱", async () => {
  const instance = randomUUID()
  const current = randomUUID()
  const other = randomUUID()
  const list = (nameRevision: number) => [
    { id: current, name: "Home", online: true, owner: true, kind: "desktop", lastSeen: 0, nameRevision },
    {
      id: other,
      name: nameRevision === 1 ? "Office" : "New Office",
      online: true,
      owner: false,
      kind: "desktop",
      lastSeen: 0,
      nameRevision,
    },
  ]
  const requests: number[] = []
  let replay: (() => void) | undefined
  const ws = new WebSocketServer({ noServer: true })
  const server = createServer(async (req, res) => {
    res.setHeader("Content-Type", "application/json")
    if (req.url === "/api/config")
      return res.end(
        JSON.stringify({
          product: "mylink-personal",
          protocol: 1,
          instance,
          registration: false,
          nameEvents: true,
        }),
      )
    if (req.url === "/api/name-events") {
      const parts = []
      for await (const part of req) parts.push(part)
      const body = JSON.parse(Buffer.concat(parts).toString())
      if (!req.headers.cookie || body.instance !== instance) return res.writeHead(403).end()
      requests.push(body.after)
      if (requests.length === 1) setTimeout(() => res.end(JSON.stringify(list(2))), 250)
      else if (requests.length === 2) replay?.()
      return
    }
    res.end(JSON.stringify({ workspace: "test", current, owner: true, devices: list(1) }))
  })
  server.on("upgrade", (req, socket, head) => {
    ws.handleUpgrade(req, socket, head, (client) => {
      replay = () => client.send(JSON.stringify(list(1)))
      replay()
      client.on("message", () => client.send("pong"))
    })
  })
  server.listen(0, "127.0.0.1")
  await once(server, "listening")
  try {
    const address = server.address()
    if (!address || typeof address === "string") throw Error("Missing mock address")
    const { stdout } = await promisify(execFile)(
      "dotnet",
      [
        "windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll",
        "--receiver",
        String(address.port),
      ],
      { timeout: 15000, windowsHide: true },
    )
    console.log(stdout)
    expect(requests).toEqual([1, 2])
  } finally {
    for (const client of ws.clients) client.terminate()
    server.closeAllConnections()
    server.close()
  }
})

test("Windows 改名使用即時連線，漏收確認時改走 HTTP，拒絕時還原", async () => {
  const instance = randomUUID()
  const current = randomUUID()
  const device = { id: current, name: "測試", online: true, owner: true, kind: "desktop", lastSeen: 0 }
  const changes: string[] = []
  const ws = new WebSocketServer({ noServer: true })
  const server = createServer(async (req, res) => {
    res.setHeader("Content-Type", "application/json")
    if (req.url === "/api/config")
      return res.end(
        JSON.stringify({
          product: "mylink-personal",
          protocol: 1,
          instance,
          registration: false,
          liveRename: true,
          quality: 1,
        }),
      )
    if (req.url === "/api/speed") return // A stalled probe must not block a rename.
    if (req.url === "/api/rename") {
      const parts = []
      for await (const part of req) parts.push(part)
      const { name } = JSON.parse(Buffer.concat(parts).toString())
      changes.push("http:" + name)
      if (name !== "備援") return res.writeHead(403).end()
      device.name = name
    }
    res.end(JSON.stringify({ workspace: "測試", current, owner: true, devices: [device] }))
  })
  server.on("upgrade", (req, socket, head) => {
    ws.handleUpgrade(req, socket, head, (client) => {
      client.send(JSON.stringify([device]))
      client.on("message", (data) => {
        const msg = data.toString()
        if (msg === "ping") return client.send("pong")
        changes.push(msg)
        if (msg === "rename:" + instance + ":即時") {
          // Send an unrelated broadcast first, followed by the real acknowledgement.
          client.send(JSON.stringify([device]))
          device.name = "即時"
          setTimeout(() => client.send(JSON.stringify([device])), 400)
        }
      })
    })
  })
  server.listen(0, "127.0.0.1")
  await once(server, "listening")
  try {
    const address = server.address()
    if (!address || typeof address === "string") throw Error("Missing mock address")
    const { stdout } = await promisify(execFile)(
      "dotnet",
      ["windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll", "--rename", String(address.port)],
      { timeout: 20000, windowsHide: true },
    )
    console.log(stdout)
    const prefix = "rename:" + instance + ":"
    expect(changes).toEqual([prefix + "即時", prefix + "備援", "http:備援", prefix + "拒絕", "http:拒絕"])
  } finally {
    for (const client of ws.clients) client.terminate()
    server.closeAllConnections()
    server.close()
  }
})

test("Windows 個人版、雙服務隔離及網頁相容性", async ({ page }) => {
  const requests: string[] = []
  const redirect = createServer((req, res) => {
    requests.push(req.headers.cookie ? "unexpected cookie" : req.url!)
    res.writeHead(302, { Location: "/unexpected" })
    res.end()
  })
  redirect.listen(0, "127.0.0.1")
  await once(redirect, "listening")
  const instance = randomUUID()
  const current = randomUUID()
  const devices = [{ id: current, name: "測試", online: true, owner: true, kind: "desktop", lastSeen: 0 }]
  const ws = new WebSocketServer({ noServer: true })
  let attempts = 0
  let pingReceived = false
  let unexpected = false
  const recovery = createServer((req, res) => {
    const probe = req.url === "/api/config"
    if (probe ? !!req.headers.cookie : req.url !== "/api/me" || !req.headers.cookie) unexpected = true
    res.setHeader("Content-Type", "application/json")
    res.end(
      JSON.stringify(
        probe
          ? { product: "mylink-personal", protocol: 1, instance, registration: false }
          : { workspace: "測試", current, owner: true, devices },
      ),
    )
  })
  recovery.on("upgrade", (req, socket, head) => {
    if (req.url !== "/api/live" || !req.headers.cookie) unexpected = true
    if (++attempts === 1) {
      socket.end("HTTP/1.1 302 Found\r\nLocation: /unexpected\r\nContent-Length: 0\r\n\r\n")
      return
    }
    ws.handleUpgrade(req, socket, head, (client) => {
      client.send(JSON.stringify(devices))
      if (attempts === 2) return client.close(1011)
      const timer = setInterval(() => client.send(JSON.stringify(devices)), 3000)
      client.once("close", () => clearInterval(timer))
      client.once("message", (data) => {
        pingReceived = data.toString() === "ping"
        client.send("pong")
        client.close(4001)
      })
    })
  })
  recovery.listen(0, "127.0.0.1")
  await once(recovery, "listening")
  try {
    const address = redirect.address()
    const live = recovery.address()
    if (!live || typeof live === "string") throw Error("Missing test socket")
    if (!address || typeof address === "string") throw Error("Missing loopback server")
    const { stdout } = await promisify(execFile)(
      "dotnet",
      [
        "windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll",
        String(address.port),
        String(live.port),
      ],
      { timeout: 75_000, windowsHide: true },
    )
    console.log(stdout.replace(/WEB-PAIR=.*/, ""))
    expect(requests).toEqual(["/api/config"])
    expect(unexpected).toBe(false)
    expect(attempts).toBe(3)
    expect(pingReceived).toBe(true)
    // The native administrator issues a one-time code for the real browser on this machine.
    const code = stdout.match(/WEB-PAIR=([A-Z2-9]{16})/)?.[1]
    expect(code).toBeTruthy()
    const url = "http://127.0.0.1:8797"
    await page.goto(url)
    await page.getByRole("button", { name: "配對裝置", exact: true }).first().click()
    await page.getByLabel("一次性配對碼").fill(code!)
    await page.getByLabel("這台裝置的名稱").fill("瀏覽器")
    await page.getByRole("button", { name: "加入裝置清單", exact: true }).click()
    await expect(page.getByText("即時同步", { exact: true })).toBeVisible()
    await expect(page.locator("article")).toHaveCount(2)
  } finally {
    redirect.close()
    for (const client of ws.clients) client.terminate()
    ws.close()
    recovery.close()
  }
})
