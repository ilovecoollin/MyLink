import { test, expect, type Page, type APIRequestContext } from "@playwright/test"
import { DatabaseSync } from "node:sqlite"
import { Invitations } from "../worker/invites"
const a = "http://127.0.0.1:8799",
  b = "http://127.0.0.1:8800"
let instance: string, otherInstance: string, key: string, otherKey: string
const send = (client: APIRequestContext, path: string, data: object, origin = a) =>
  client.post(origin + "/api/" + path, { headers: { Origin: origin }, data })
const call = (client: APIRequestContext, path: string, data: object) =>
  send(client, "collab/" + path, { instance, ...data })
const click = (p: Page, name: string) => p.getByRole("button", { name, exact: true }).click()
const inviteData = { name: "陳老師・辦公室", purpose: "file" }
test.beforeAll(async ({ playwright }) => {
  for (const origin of [a, b]) {
    const client = await playwright.request.newContext()
    const config = await (await client.get(origin + "/api/config")).json()
    expect(config.collaboration).toBe(1)
    const result = await send(
      client,
      "create",
      { invite: "collaboration-test-activation", name: "私人電腦", workspace: "私人帳號" },
      origin,
    )
    const login = await result.json()
    if (origin === a) {
      instance = config.instance
      key = login.loginKey
    } else {
      otherInstance = config.instance
      otherKey = login.loginKey
    }
    await client.dispose()
  }
})
test.beforeEach(async ({ page }) => {
  expect((await send(page.request, "login", { key, name: "私人電腦" })).ok()).toBeTruthy()
  await page.goto(a)
  await expect(page.getByText("即時同步")).toBeVisible()
})
test("跨服務訪客不帶 Cookie，雙方同意、結束與清單隔離", async ({ page, browser }) => {
  const visitor = await browser.newContext({ viewport: { width: 390, height: 844 } })
  try {
    const other = await visitor.newPage()
    expect(
      (await send(visitor.request, "login", { key: otherKey, name: "另一部私人電腦" }, b)).ok(),
    ).toBeTruthy()
    await other.goto(b)
    await expect(other.getByText("即時同步")).toBeVisible()
    const before = (await visitor.request.storageState()).cookies
    await click(page, "建立協作邀請")
    await page.getByLabel("本次稱呼與裝置別名").fill("陳老師・辦公室")
    await click(page, "產生一次性邀請")
    const link = await page.locator(".share").innerText()
    const guest = await visitor.newPage()
    const calls: string[] = []
    const leaked: string[] = []
    guest.on("request", async (r) => {
      if (!r.url().includes("/api/")) return
      calls.push(new URL(r.url()).pathname)
      const h = await r.allHeaders()
      if (h.cookie || h.authorization || r.url().includes("#mli1=") || h.referer)
        leaked.push("private headers")
    })
    await guest.goto(link)
    await expect(guest.getByText(/邀請方 · 陳老師/)).toBeVisible()
    expect(guest.url()).toBe(a + "/#guest")
    await expect(guest.getByText("我的裝置")).toHaveCount(0)
    await guest.getByLabel("本次稱呼與裝置別名").fill("郭老師・教室")
    await click(guest, "接受並核對")
    await expect(page.locator(".verification")).toHaveText(/^\d{6}$/)
    expect(await page.locator(".verification").innerText()).toBe(
      await guest.locator(".verification").innerText(),
    )
    await expect(page.locator(".share")).toHaveCount(0)
    expect(await guest.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true)
    await guest.screenshot({ path: "artifacts/guest-check.png", fullPage: true })
    await click(guest, "核對相符，我同意")
    await expect(guest.getByText(/已確認，等候/)).toBeVisible()
    await expect(page.locator(".ready")).toHaveCount(0)
    await click(page, "核對相符，我同意")
    await expect(page.locator(".ready")).toBeVisible()
    await expect(guest.locator(".ready")).toBeVisible()
    await click(page, "結束協作")
    await expect(guest.getByRole("status")).toContainText("已被使用")
    expect(calls.length).toBeGreaterThan(3)
    expect(calls.every((p) => p.startsWith("/api/collab/guest/"))).toBe(true)
    expect(leaked).toEqual([])
    expect((await visitor.request.storageState()).cookies).toEqual(before)
    await expect(page.locator("article")).toHaveCount(2)
    await expect(other.locator("article")).toHaveCount(2)
    await guest.reload()
    await expect(guest.getByText(/無效的邀請/)).toBeVisible()
  } finally {
    await visitor.close()
  }
})
test("同時接受只有一人成功，禁止配對碼、錯誤用途、重播及其他裝置冒用", async ({ page, playwright }) => {
  const host = page.request
  const outsider = await playwright.request.newContext()
  const guest = await playwright.request.newContext()
  try {
    await send(outsider, "login", { name: "另一台", key })
    const time = Date.now()
    const made = await (await call(host, "create", inviteData)).json()
    const { invite, id } = made
    expect(made.expires - time).toBeGreaterThan(299000)
    expect(made.expires - time).toBeLessThan(305000)
    expect((await call(host, "create", inviteData)).status()).toBe(409)
    expect((await call(outsider, "status", { id })).status()).toBe(410)
    expect((await call(host, "guest/preview", { invite })).status()).toBe(403)
    expect((await call(guest, "guest/preview", { invite, instance: otherInstance })).status()).toBe(409)
    expect((await call(guest, "guest/preview", { invite: "AAAA-BBBB-CCCC-DDDD" })).status()).toBe(410)
    expect((await send(guest, "join", { name: "假的", code: invite })).status()).toBe(401)
    expect((await call(guest, "guest/accept", { invite, name: "同事", purpose: "assist" })).status()).toBe(
      409,
    )
    const calls = await Promise.all(
      ["甲", "乙"].map((name) => call(guest, "guest/accept", { invite, name, purpose: "file" })),
    )
    expect(calls.map((x) => x.status()).sort()).toEqual([200, 410])
    const result = await calls.find((r) => r.ok())!.json()
    const { code, ticket } = result
    expect(JSON.stringify(result)).not.toContain("私人")
    expect(result).not.toHaveProperty("devices")
    expect(result).not.toHaveProperty("session")
    expect((await guest.storageState()).cookies).toEqual([])
    expect((await guest.get(a + "/api/me")).status()).toBe(401)
    expect((await call(guest, "guest/preview", { invite })).status()).toBe(410)
    expect((await call(guest, "guest/status", { ticket: invite })).status()).toBe(410)
    expect((await call(host, "confirm", { id, code: "wrong", purpose: "file" })).status()).toBe(409)
    expect((await call(guest, "guest/confirm", { ticket, code, purpose: "assist" })).status()).toBe(409)
    expect((await call(outsider, "confirm", { id, code, purpose: "file" })).status()).toBe(410)
    expect((await call(host, "confirm", { id, code, purpose: "file" })).ok()).toBe(true)
    expect((await (await call(guest, "guest/status", { ticket })).json()).phase).toBe("checking")
    await send(host, "logout", {})
    expect((await call(guest, "guest/status", { ticket })).status()).toBe(410)
  } finally {
    await guest.dispose()
    await outsider.dispose()
  }
})
test("拒絕、撤銷及中斷連線均使原邀請失效", async ({ page, request }) => {
  const make = async () => (await call(page.request, "create", { ...inviteData, purpose: "assist" })).json()
  const one = await make()
  expect((await call(request, "guest/decline", { invite: one.invite })).ok()).toBe(true)
  expect((await call(page.request, "status", { id: one.id })).status()).toBe(410)
  const two = await make()
  expect((await call(page.request, "stop", { id: two.id })).ok()).toBe(true)
  expect((await call(request, "guest/preview", { invite: two.invite })).status()).toBe(410)
  const three = await make()
  await page.close()
  await expect
    .poll(async () => (await call(request, "guest/preview", { invite: three.invite })).status())
    .toBe(410)
})
test("受邀端失去聯絡超過三十秒，邀請與訪客憑證皆失效", async ({ page, request }) => {
  const { invite, id } = await (await call(page.request, "create", inviteData)).json()
  const { ticket } = await (
    await call(request, "guest/accept", { invite, purpose: "file", name: "同事" })
  ).json()
  expect(ticket).toBeTruthy()
  const heartbeat = async () => (await call(page.request, "status", { id })).status()
  await new Promise((resolve) => setTimeout(resolve, 16000))
  expect(await heartbeat()).toBe(200)
  await new Promise((resolve) => setTimeout(resolve, 15000))
  expect(await heartbeat()).toBe(410)
  expect((await call(request, "guest/status", { ticket })).status()).toBe(410)
})

test("固定期限到達時，即使雙方仍在更新狀態也不能延長協作", async () => {
  // Use a real SQLite in-memory database and an injected clock, never a clock override on the Worker.
  const db = new DatabaseSync(":memory:")
  try {
    db.exec("CREATE TABLE devices(id,session,expires); INSERT INTO devices VALUES('local','owner',900000)")
    const storage = {
      sql: {
        exec: (query: string, ...params: any[]) => {
          const stmt = db.prepare(query)
          const result = stmt.all(...params)
          return { toArray: () => result, one: () => result[0] }
        },
      },
      transactionSync: <T>(action: () => T) => action(),
    }
    let now = 0
    const room = new Invitations(
      storage as never,
      () => true,
      () => now,
    )
    const host = (op: string, data: object) => room.act(op, { ...data }, "owner")
    const guest = (op: string, data: object) => room.act("guest/" + op, { ...data }, null)
    const one = await host("create", inviteData)
    if (!("invite" in one)) throw Error("Missing invitation")
    const accepted = await guest("accept", { invite: one.invite, name: "同事", purpose: "file" })
    if (!("ticket" in accepted)) throw Error("Missing ticket")
    const { ticket, code } = accepted
    const { id } = one
    await host("confirm", { id, code, purpose: "file" })
    expect(await guest("confirm", { ticket, code, purpose: "file" })).toMatchObject({ phase: "ready" })
    for (now = 20000; now < 300000; now += 20000) {
      await host("status", { id })
      await guest("status", { ticket })
    }
    now = 299999
    expect(await host("status", { id })).toMatchObject({ phase: "ready", expires: 300000 })
    now = 300000
    await expect(guest("status", { ticket })).rejects.toMatchObject({ status: 410 })
    await expect(host("status", { id })).rejects.toMatchObject({ status: 410 })
  } finally {
    db.close()
  }
})
