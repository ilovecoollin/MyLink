import { test, expect } from "@playwright/test"
test("獨立個人服務只允許一位初始管理者，啟用後仍可登入和配對", async ({ page, playwright, baseURL }) => {
  const url = baseURL!
  const admin = await playwright.request.newContext({ baseURL, extraHTTPHeaders: { Origin: url } })
  const other = await playwright.request.newContext({ baseURL, extraHTTPHeaders: { Origin: url } })
  const config = async () => (await admin.get("/api/config")).json()
  try {
    expect(await config()).toMatchObject({
      product: "mylink-personal",
      protocol: 1,
      instance: "local-personal",
      registration: true,
    })
    await page.goto("/")
    await expect(page.getByLabel("一次性啟用碼")).toBeVisible()
    const data = { workspace: "個人空間", name: "辦公室", invite: "test-only-local-activation" }
    expect((await admin.post("/api/create", { data: { ...data, invite: "wrong" } })).status()).toBe(403)
    expect((await config()).registration).toBe(true)
    const responses = await Promise.all([admin, other].map((client) => client.post("/api/create", { data })))
    expect(responses.map((r) => r.status()).sort()).toEqual([200, 409])
    const winner = responses.findIndex((r) => r.ok())
    const { loginKey } = await responses[winner].json()
    const [a, b] = winner === 0 ? [admin, other] : [other, admin]
    expect((await config()).registration).toBe(false)
    await page.reload()
    await expect(page.getByRole("button", { name: "建立帳號", exact: true })).toBeDisabled()
    await page.getByLabel("管理者登入金鑰").fill(loginKey)
    await page.getByLabel("這台裝置的名稱").fill("家中")
    await page.getByRole("button", { name: "登入並註冊本機" }).click()
    await expect(page.getByText("即時同步")).toBeVisible()
    const { code } = await (await a.post("/api/pair", { data: {} })).json()
    expect((await b.post("/api/join", { data: { code, name: "筆電" } })).ok()).toBe(true)
    await expect(page.locator("article")).toHaveCount(3)
    await page.getByRole("button", { name: "新增裝置", exact: true }).click()
    await expect(page.locator("dialog .service-id")).toContainText("local-personal")
    expect((await b.post("/api/create", { data })).status()).toBe(409)
  } finally {
    await admin.dispose()
    await other.dispose()
  }
})
