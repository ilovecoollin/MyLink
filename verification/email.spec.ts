import { test, expect } from "@playwright/test"
import { execFile } from "node:child_process"
import { promisify } from "node:util"

test("同一個信箱在網頁及 Windows 登入，連結須確認且不可重用", async ({ page, browser, request, baseURL }) => {
  const headers = { Origin: baseURL! }
  const { instance, emailLogin, quality } = await (await request.get("/api/config")).json()
  expect(emailLogin).toBe(true)
  expect(quality).toBe(1)
  const post = (op: string, data: object) =>
    request.post("/api/email/" + op, { headers, data: { instance, ...data } })
  const info = { email: "teacher@example.com", name: "書房", kind: "desktop" }
  const mail = async () =>
    ((await (await request.get("/fixture")).json()) as string).match(/#approve=([A-Za-z0-9_-]{43})/)?.[1] ??
    ""
  const reset = () => request.post("/fixture", { headers })
  expect((await post("start", info)).status()).toBe(409)
  expect(
    (
      await request.post("/api/create", {
        headers,
        data: { workspace: "個人", name: "家中", invite: "local-test" },
      })
    ).ok(),
  ).toBe(true)
  expect((await post("start", { ...info, email: "other@example.com" })).status()).toBe(403)
  expect((await post("start", { ...info, instance: "other" })).status()).toBe(409)
  const inbox = await browser.newPage()
  try {
    await request.post("/fixture?fail", { headers })
    const failure = await post("start", info)
    expect(failure.status()).toBe(503)
    expect(await failure.text()).toContain("E_RECIPIENT_NOT_ALLOWED")
    expect(await failure.text()).not.toContain("private details")
    for (const op of ["reject", "cancel"]) {
      await reset()
      const { claim } = await (await post("start", info)).json()
      const token = await mail()
      expect(token).toHaveLength(43)
      expect((await post("start", info)).status()).toBe(429)
      expect((await post("finish", { token })).status()).toBe(410)
      expect((await post("approve", { token: claim })).status()).toBe(410)
      expect(await (await post("finish", { token: claim })).json()).toEqual({ pending: true })
      expect((await post(op, { token: op === "reject" ? token : claim })).ok()).toBe(true)
      expect((await post("approve", { token })).status()).toBe(410)
      expect((await post("finish", { token: claim })).status()).toBe(410)
    }
    await reset()
    await page.goto("/")
    await page.getByLabel("Cloudflare 登入 Email").fill("Teacher@example.com")
    await page.getByLabel("這台裝置的名稱").fill(info.name)
    await page.getByRole("button", { name: "寄送登入連結" }).click()
    await expect(page.getByText("請到信箱確認登入")).toBeVisible()
    const token = await mail()
    await inbox.goto("/#approve=" + token)
    await expect(inbox.getByRole("heading", { name: info.name })).toBeVisible()
    expect(new URL(inbox.url()).hash).toBe("")
    await expect(page.getByText("請到信箱確認登入")).toBeVisible()
    await inbox.getByRole("button", { name: "確認登入" }).click()
    await expect(inbox.getByText(/已確認登入/)).toBeVisible()
    await expect(page.getByText("即時同步")).toBeVisible({ timeout: 8000 })
    await expect(page.locator("article")).toHaveCount(2)
    await expect(page.locator("article .offline")).toHaveCount(1)
    await expect(page.locator("article .online")).toHaveAttribute("title", /kbps/)
    expect((await post("approve", { token })).status()).toBe(410)
    expect((await (await page.request.get("/api/me")).json()).owner).toBe(false)
    expect((await inbox.request.get("/api/me")).status()).toBe(401)
    if (process.platform === "win32") {
      await reset()
      const desktop = promisify(execFile)(
        "dotnet",
        ["windows/MyLink.Tests/bin/Release/net10.0-windows/MyLink.Tests.dll", "--email"],
        { timeout: 20000 },
      ).then(
        (x) => x.stdout,
        (e) => String(e),
      )
      await expect.poll(mail).toHaveLength(43)
      await inbox.goto("/#approve=" + (await mail()))
      await expect(inbox.getByRole("heading", { name: "測試筆電" })).toBeVisible()
      await inbox.getByRole("button", { name: "確認登入" }).click()
      expect(await desktop).toContain("PASS Windows email login and sync")
      await expect(page.locator("article")).toHaveCount(3)
    }
  } finally {
    await inbox.close()
  }
})
