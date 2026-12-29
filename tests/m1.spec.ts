import { test, expect, type Page, type APIRequestContext } from "@playwright/test"

const origin = "http://127.0.0.1:8791"
const invite = "test-only-invite-not-for-production"
const owner = { workspace: "資訊組測試", name: "辦公室", invite }
const post = (http: APIRequestContext, path: string, data: object = {}) =>
  http.post("/api/" + path, { data, headers: { Origin: origin } })
const click = (p: Page, name: string) => p.getByRole("button", { name, exact: true }).click()
async function create(p: Page) {
  await p.goto("/")
  await p.getByLabel("帳號名稱").fill(owner.workspace)
  await p.getByLabel("註冊密鑰").fill(invite)
  await p.getByLabel("這台裝置的名稱").fill(owner.name)
  await click(p, "建立帳號並註冊本機")
  await expect(p.locator("dialog code")).toBeVisible()
  const key = await p.locator("dialog code").innerText()
  await click(p, "我已妥善保存")
  await expect(p.getByText("即時同步")).toBeVisible()
  return key
}
test("兩個獨立瀏覽器配對、同步、離線、重連、移除", async ({ page, browser }) => {
  await create(page)
  await click(page, "新增裝置")
  const code = await page.locator("dialog code").innerText()
  const other = await browser.newContext({ viewport: { width: 390, height: 844 } })
  const peer = await other.newPage()
  await peer.goto(origin)
  await click(peer, "配對裝置")
  await peer.getByLabel("一次性配對碼").fill(code)
  await peer.getByLabel("這台裝置的名稱").fill("家中筆電")
  await click(peer, "筆記型電腦")
  await click(peer, "加入裝置清單")
  for (const p of [page, peer]) {
    await expect(p.locator("article .status.online")).toHaveCount(2)
    await expect(p.locator("article")).toHaveCount(2)
    await expect(p.locator("dialog")).toBeHidden()
    expect(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy()
  }
  await expect(peer.getByRole("button", { name: "新增裝置" })).toHaveCount(0)
  await page.screenshot({ path: ".wrangler/devices.png" })
  await peer.screenshot({ path: ".wrangler/mobile.png" })
  await click(peer, "重新命名")
  await peer.getByLabel("裝置名稱").fill("家中電腦")
  await click(peer, "儲存")
  const remote = page.locator("article").filter({ hasText: "家中電腦" })
  await expect(remote).toBeVisible()
  await peer.close()
  await expect(remote.locator(".status")).toContainText("離線")
  const reopened = await other.newPage()
  await reopened.goto(origin)
  await expect(remote.locator(".status")).toHaveText("在線")
  await click(page, "移除 家中電腦")
  await click(page, "確認移除")
  await expect(page.locator("article")).toHaveCount(1)
  await expect(reopened.getByText("登入已結束", { exact: false })).toBeVisible()
  expect((await other.request.get(origin + "/api/me")).status()).toBe(401)
  await other.close()
})

test("金鑰再次登入能辨識原來的瀏覽器，登出立即失效", async ({ page }) => {
  const key = await create(page)
  const initial = await (await page.request.get("/api/me")).json()
  const cookies = await page.context().cookies()
  const credential = cookies.find((c) => c.name === "ml_session")
  expect(credential?.httpOnly).toBe(true)
  expect(credential?.sameSite).toBe("Strict")
  expect(JSON.stringify(initial)).not.toContain(key)
  await click(page, "登出")
  await click(page, "確認登出")
  await expect(page.getByLabel("管理者登入金鑰")).toBeVisible()
  expect(
    (await page.request.get("/api/me", { headers: { Cookie: "ml_session=" + credential?.value } })).status(),
  ).toBe(401)
  await page.getByLabel("管理者登入金鑰").fill(key)
  await page.getByLabel("這台裝置的名稱").fill("辦公室主機")
  await click(page, "登入並註冊本機")
  await expect(page.locator("article")).toHaveCount(1)
  const after = await (await page.request.get("/api/me")).json()
  expect(after.current).toBe(initial.current)
  expect(after.owner).toBe(true)
})

test("拒絕未授權註冊、無效金鑰、跨站請求和無效格式", async ({ request }) => {
  expect((await post(request, "create", { ...owner, invite: "bad" })).status()).toBe(403)
  expect((await post(request, "login", { key: "wrong", name: "裝置" })).status()).toBe(401)
  expect(
    (
      await request.post("/api/create", { headers: { Origin: "https://invalid.example" }, data: owner })
    ).status(),
  ).toBe(403)
  expect((await post(request, "create", { ...owner, name: " " })).status()).toBe(400)
  expect((await post(request, "login", { key: "x".repeat(2500) })).status()).toBe(413)
  expect((await request.get("/api/me")).status()).toBe(401)
  expect((await post(request, "pair")).status()).toBe(401)
})

test("一次性配對碼競爭、取消、重發、隔離與權限檢查", async ({ request, playwright }) => {
  const a = await (await post(request, "create", owner)).json()
  const b = await playwright.request.newContext({ baseURL: origin })
  const c = await playwright.request.newContext({ baseURL: origin })
  const issue = async () => (await (await post(request, "pair")).json()).code
  const cancelled = await issue()
  await post(request, "cancel-pair")
  expect((await post(b, "join", { name: "乙", code: cancelled })).status()).toBe(401)
  const old = await issue()
  const code = await issue()
  expect((await post(b, "join", { name: "乙", code: old })).status()).toBe(401)
  const race = await Promise.all([
    post(b, "join", { name: "乙", code }),
    post(c, "join", { name: "丙", code }),
  ])
  expect(race.map((r) => r.status()).sort()).toEqual([200, 401])
  const [member, separate] = race[0].ok() ? [b, c] : [c, b]
  expect((await post(member, "pair")).status()).toBe(403)
  expect((await post(member, "remove", { id: a.current })).status()).toBe(403)
  const foreign = await (await post(separate, "create", owner)).json()
  expect(foreign.devices).toHaveLength(1)
  expect((await post(request, "remove", { id: foreign.current })).status()).toBe(404)
  expect((await (await request.get("/api/me")).json()).devices).toHaveLength(2)
  await b.dispose()
  await c.dispose()
})

test("關閉單一分頁不會將同一裝置標為離線，登出會作廢尚未使用的配對碼", async ({ page, request }) => {
  await create(page)
  const tab = await page.context().newPage()
  await tab.goto("/")
  await expect(tab.getByText("即時同步")).toBeVisible()
  await expect(tab.locator("article")).toHaveCount(1)
  await tab.close()
  const devices = (await (await page.request.get("/api/me")).json()).devices
  expect(devices).toHaveLength(1)
  expect(devices[0].online).toBe(true)
  const { code } = await (await post(page.request, "pair")).json()
  await post(page.request, "logout")
  expect((await post(request, "join", { name: "另一台", code })).status()).toBe(401)
})

test("中斷 WebSocket 後恢復即時同步，裝置不重複", async ({ page }) => {
  let disconnect: () => Promise<void>
  let connections = 0
  await page.routeWebSocket("**/api/live", (route) => {
    const server = route.connectToServer()
    connections++
    disconnect = async () => {
      await route.close({ code: 4000 })
      await server.close()
    }
  })
  await create(page)
  await disconnect!()
  await expect(page.getByText("重新連線中")).toBeVisible()
  await expect(page.getByText("即時同步")).toBeVisible({ timeout: 10000 })
  expect(connections).toBeGreaterThan(1)
  await expect(page.locator("article")).toHaveCount(1)
})
