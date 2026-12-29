import { expect, test } from "@playwright/test"
import { createServer } from "node:http"
import { execFile } from "node:child_process"
import { promisify } from "node:util"
import { once } from "node:events"
import { randomUUID } from "node:crypto"
import { WebSocketServer } from "ws"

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
        "windows/MyLink.Tests/bin/Release/net10.0-windows/MyLink.Tests.dll",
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
