import test from "node:test"
import assert from "node:assert/strict"
import { setTimeout as delay } from "node:timers/promises"
import { once } from "node:events"
import { chromium } from "playwright"
import { makeCloud, planFor, deployArgs, validateLabel } from "../cloudflare.mjs"
import { newSession, startSetup } from "../service.mjs"

const id = "a".repeat(32)
const profile = { id, name: "教學用帳號" }
function fakeApi(options = {}) {
  const calls = []
  let domain = options.newDomain ? null : "test-teacher"
  let instance = options.update ? "1a1a1a1a-1234-4bba-9111-1234567890ab" : null
  let published = false
  const invoke = async (args, account) => {
    calls.push({ args, account })
    if (args[0] === "login") return ""
    if (args[0] === "whoami")
      return JSON.stringify({
        loggedIn: true,
        email: "owner@example.com",
        authType: "OAuth Token",
        accounts: [profile],
      })
    if (args[0] === "auth") return JSON.stringify({ type: "oauth", token: "not-a-real-token" })
    if (args[0] === "deploy" && !args.includes("--dry-run")) {
      if (!args.includes("--keep-vars"))
        instance = args.find((x) => x.startsWith("PERSONAL_INSTANCE:")).split(":")[1]
      published = true
      if (options.fail) throw new Error("private debug text")
    }
    return ""
  }
  const request = async (url, init) => {
    calls.push({ url, method: init.method })
    if (url.startsWith("https://api.cloudflare.com/")) {
      assert.equal(init.headers.Authorization, "Bearer not-a-real-token")
      assert.equal(init.redirect, "error")
      if (options.denied) return Response.json({ success: false, errors: [{ code: 10000 }] }, { status: 403 })
      if (url.endsWith("/subdomain")) {
        if (init.method === "PUT") domain = JSON.parse(init.body).subdomain
        if (domain) return Response.json({ success: true, result: { subdomain: domain } })
      } else if (options.update)
        return Response.json({
          success: true,
          result: {
            bindings: [
              { name: "PERSONAL_INSTANCE", type: "plain_text", text: instance },
              { name: "ACTIVATION_HASH", type: "plain_text", text: "f".repeat(64) },
              {
                name: "REGISTRY",
                type: "durable_object_namespace",
                class_name: "Registry",
                namespace_id: options.namespace ?? "original",
              },
            ],
          },
        })
      else if (options.exists) return Response.json({ success: true, result: { bindings: [] } })
      return Response.json({ success: false, errors: [{ code: 10007 }] }, { status: 404 })
    }
    assert.equal(init.headers, undefined)
    if (url.endsWith("/api/config")) {
      return Response.json({
        product: "mylink-personal",
        protocol: 1,
        instance: options.unverified ? "mismatch" : instance,
        registration: !options.update,
        collaboration: published ? 1 : undefined,
        emailLogin: published,
        quality: 1,
        liveRename: true,
        nameEvents: true,
        desktop: 1,
        deviceControl: 1,
      })
    }
    return new Response('<div id="app"></div>')
  }
  return { cloud: makeCloud({ invoke, request, wait: async () => {} }), calls }
}

test("取消登入不接受舊授權結果，舊分頁不能取消新登入，等待逾時後可重試", async () => {
  const attempts = []
  const { command } = newSession({
    login: (signal) => new Promise((resolve) => attempts.push({ signal, resolve })),
  }, 200)
  const first = await command("login")
  await assert.rejects(command("login"), /執行中/)
  assert.equal((await command("cancel-login", first)).busy, false)
  assert.ok(attempts[0].signal.aborted)
  const second = await command("login")
  assert.notEqual(first.loginId, second.loginId)
  attempts[0].resolve([profile])
  const current = await command("cancel-login", first)
  assert.equal(current.loginId, second.loginId)
  assert.deepEqual(current.accounts, [])
  await once(attempts[1].signal, "abort", { signal: AbortSignal.timeout(2000) })
  const ended = await command("state")
  assert.equal(ended.busy, false)
  assert.match(ended.loginMessage, /逾時/)
  await command("login")
  attempts[2].resolve([profile])
  await delay(0)
  assert.deepEqual((await command("state")).accounts, [profile])
})

test("等待授權時返回、重載、取消、重試及直接關閉，均可停止後端登入", async (t) => {
  const signals = []
  const cloud = makeCloud({
    invoke: async ([name], account, timeout, signal) => {
      assert.equal(name, "login")
      signals.push(signal)
      await once(signal, "abort")
      throw new Error("private CLI diagnostic")
    },
  })
  const { url, stop } = await startSetup({ cloud })
  t.after(stop)
  const browser = await chromium.launch({
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
  })
  t.after(() => browser.close())
  const context = await browser.newContext({ viewport: { width: 1280, height: 840 } })
  const page = await context.newPage()
  page.setDefaultTimeout(5000)
  const button = (name) => page.getByRole("button", { name, exact: true })
  await page.goto(url)
  await button("登入 Cloudflare").click()
  await button("取消登入").waitFor()
  assert.ok(await button("關閉精靈").isEnabled())
  // An external tab can disappear without sending any callback.
  const tab = await page.context().newPage()
  await tab.close()
  await page.bringToFront()
  await page.reload()
  await button("取消登入").waitFor()
  await page.screenshot({ path: ".wrangler/personal-login-wait.png", fullPage: true })
  await button("取消登入").click()
  await page.getByText(/已取消登入/).waitFor()
  assert.ok(signals[0].aborted)
  assert.ok(await button("登入 Cloudflare").isEnabled())
  await button("登入 Cloudflare").click()
  await button("取消登入").waitFor()
  await button("關閉精靈").click()
  await page.getByText("部署精靈已關閉").waitFor()
  assert.ok(signals[1].aborted)
  await delay(650)
  assert.equal(await page.getByRole("alert").count(), 0)
  assert.equal(await page.getByRole("status").count(), 0)
  await assert.rejects(fetch(new URL(url).origin))
})

test("精靈結束會取消登入後的帳號查詢，且不可中斷進行中的其他操作", async () => {
  const ready = Promise.withResolvers()
  const cloud = makeCloud({
    invoke: async ([name], account, timeout, signal) => {
      if (name === "login") return ""
      assert.equal(name, "whoami")
      ready.resolve(signal)
      await once(signal, "abort")
      throw new Error("aborted")
    },
  })
  const { url, stop } = await startSetup({ cloud })
  const { origin, hash } = new URL(url)
  const res = await fetch(origin + "/setup/login", {
    method: "POST",
    headers: { Origin: origin, "X-MyLink-Session": hash.slice(1), "Content-Type": "application/json" },
    body: "{}",
  })
  assert.equal(res.status, 200)
  await res.json()
  const signal = await ready.promise
  stop()
  assert.ok(signal.aborted)
  const finish = Promise.withResolvers()
  const session = newSession({ check: () => finish.promise })
  const dry = session.command("dry")
  assert.equal(session.canClose(), false)
  assert.equal((await session.command("cancel-login")).busy, true)
  finish.resolve()
  await dry
  assert.equal(session.canClose(), true)
})

test("檢查名稱，啟用碼不出現在上傳參數與伺服器設定", () => {
  for (const v of ["a.b", "aaa/../b", " --config", "x;cmd", "-x", "UPPER", "x-", "x".repeat(64), null])
    assert.throws(() => validateLabel(v))
  const plan = planFor(id, "mylink-personal", "teacher", false)
  assert.equal(plan.url, "https://mylink-personal.teacher.workers.dev")
  const args = deployArgs(plan, false)
  assert.ok(args.includes("--strict"))
  assert.ok(!args.join(" ").includes(plan.activation))
  assert.ok(args.some((v) => /^ACTIVATION_HASH:[a-f0-9]{64}$/.test(v)))
})

test("升級必須明確確認，保留原變數及識別碼，資料庫變動時停止", async () => {
  const options = { update: true }
  const { cloud, calls } = fakeApi(options)
  const { command } = newSession(cloud)
  await command("accounts")
  await command("select", { account: id })
  await assert.rejects(command("prepare", { name: "mylink" }), /同名/)
  const { plan } = await command("upgrade", { name: "mylink" })
  assert.equal(plan.update, true)
  assert.equal(plan.activation, undefined)
  assert.equal(plan.verifier, undefined)
  const confirm = { instance: plan.instance, confirm: true }
  await assert.rejects(command("publish", confirm))
  options.namespace = "changed"
  await assert.rejects(command("publish", { ...confirm, update: true }), /資料庫已變更/)
  assert.equal(
    calls.some((c) => c.args?.[0] === "deploy" && !c.args.includes("--dry-run")),
    false,
  )
  options.namespace = "original"
  const final = await command("publish", { ...confirm, update: true })
  assert.equal(final.result.verified, true)
  assert.equal(final.plan.instance, plan.instance)
  const publish = calls.find((c) => c.args?.[0] === "deploy" && !c.args.includes("--dry-run"))
  assert.ok(publish.args.includes("--keep-vars"))
  assert.ok(publish.args.some((arg) => /^LOGIN_EMAIL_HASH:[a-f0-9]{64}$/.test(arg)))
  assert.ok(!publish.args.some((arg) => /^(PERSONAL_INSTANCE|ACTIVATION_HASH):|owner@example/.test(arg)))
  assert.ok(!calls.some((c) => c.method === "PUT"))
})

test("精靈的更新頁顯示原服務且不提供新的啟用碼", async (t) => {
  const { cloud, calls } = fakeApi({ update: true })
  const { url, stop } = await startSetup({ cloud })
  t.after(stop)
  const browser = await chromium.launch({
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
  })
  t.after(() => browser.close())
  const page = await browser.newPage()
  page.setDefaultTimeout(12_000)
  const button = (name) => page.getByRole("button", { name, exact: true })
  await page.goto(url)
  await button("登入 Cloudflare").click()
  await button("讀取帳號子網域").click()
  await button("檢查既有服務更新").click()
  await page.getByText("確認更新至 v0.2.47").waitFor()
  assert.equal(await page.getByText("一次性啟用碼", { exact: true }).count(), 0)
  assert.equal(await button("確認更新").isEnabled(), false)
  assert.ok(!calls.some((c) => c.args?.[0] === "deploy"))
  await page.getByRole("checkbox").check()
  await button("確認更新").click()
  await page.getByText("你的 MyLink 已就緒").waitFor()
  assert.equal(await page.getByTestId("instance").count(), 0)
})

test("缺少同意、帳號錯誤、同名服務及權限不明時都不寫入", async () => {
  for (const option of [{ exists: true }, { denied: true }, {}]) {
    const { cloud, calls } = fakeApi(option)
    const { command } = newSession(cloud)
    await command("accounts")
    await assert.rejects(command("select", { account: "b".repeat(32) }))
    if (option.denied) await assert.rejects(command("select", { account: id }), /權限不足/)
    else {
      await command("select", { account: id })
      if (option.exists) await assert.rejects(command("prepare", { name: "mylink" }), /同名/)
      else {
        const { plan } = await command("prepare", { name: "mylink" })
        await assert.rejects(command("publish", { instance: plan.instance, confirm: false }))
        await assert.rejects(command("publish", { instance: "wrong", confirm: true }))
      }
    }
    assert.ok(!calls.some((c) => c.method === "PUT" || c.args?.[0] === "deploy"))
  }
})

test("預覽後同名 Worker 被建立，正式上傳前再次檢查", async () => {
  const option = {}
  const { cloud, calls } = fakeApi(option)
  const { command } = newSession(cloud)
  await command("accounts")
  await command("select", { account: id })
  const { plan } = await command("prepare", { name: "mylink" })
  option.exists = true
  await assert.rejects(command("publish", { instance: plan.instance, confirm: true }), /同名/)
  assert.equal(calls.filter((c) => c.args?.[0] === "deploy" && !c.args.includes("--dry-run")).length, 0)
})

test("網站識別碼不符不報成功，重試只驗證而不重發部署", async () => {
  const options = { unverified: true, fail: true }
  const { cloud, calls } = fakeApi(options)
  const { command } = newSession(cloud)
  await command("accounts")
  await command("select", { account: id })
  const { plan } = await command("prepare", { name: "mylink" })
  const publish = () => command("publish", { instance: plan.instance, confirm: true })
  const publishing = publish()
  await assert.rejects(publish(), /執行中/)
  const status = await publishing
  assert.equal(status.result.verified, false)
  assert.equal(status.result.completed, false)
  assert.ok(!JSON.stringify(status).includes("private debug text"))
  await assert.rejects(publish(), /已送出/)
  options.unverified = false
  assert.equal((await command("verify")).result.verified, true)
  assert.equal(calls.filter((c) => c.args?.[0] === "deploy" && !c.args.includes("--dry-run")).length, 1)
  assert.equal(calls.filter((c) => c.method === "PUT").length, 0)
})

test("驗證失敗不回填，重驗成功只交給 Windows 公開網址", async (t) => {
  const options = { unverified: true }
  const { cloud } = fakeApi(options)
  const received = []
  const { url, stop } = await startSetup({ cloud, onVerified: (...args) => received.push(args) })
  t.after(stop)
  const { origin, hash } = new URL(url)
  async function call(action, data = {}) {
    const response = await fetch(origin + "/setup/" + action, {
      method: "POST",
      headers: { Origin: origin, "X-MyLink-Session": hash.slice(1), "Content-Type": "application/json" },
      body: JSON.stringify(data),
    })
    assert.equal(response.status, 200)
    return response.json()
  }
  await call("accounts")
  await call("select", { account: id })
  const { plan } = await call("prepare", { name: "mylink" })
  await call("publish", { instance: plan.instance, confirm: true })
  assert.deepEqual(received, [])
  options.unverified = false
  await call("verify")
  await call("state")
  assert.deepEqual(received, [["https://mylink.test-teacher.workers.dev"]])
})

test("本機服務拒絕跨站操作及缺少本機憑證的操作，允許真正的離線部署演練", async (t) => {
  const { url, stop } = await startSetup()
  t.after(stop)
  const { origin, hash } = new URL(url)
  const call = (source, key) =>
    fetch(origin + "/setup/dry", {
      method: "POST",
      headers: {
        Origin: source,
        "X-MyLink-Session": key,
        "Content-Type": "application/json",
      },
      body: "{}",
    })
  assert.equal((await call(origin, "bad")).status, 403)
  assert.equal((await call("https://wrong.invalid", hash.slice(1))).status, 403)
  const result = await call(origin, hash.slice(1))
  assert.equal(result.status, 200)
  assert.match((await result.json()).status, /演練通過/)
})

test("瀏覽器操作四個步驟，新子網域經同意才建立，Cloudflare 呼叫由測試替身處理", async (t) => {
  const { cloud, calls } = fakeApi({ newDomain: true })
  const verified = []
  const { url, stop } = await startSetup({ cloud, onVerified: (...args) => verified.push(args) })
  t.after(stop)
  const browser = await chromium.launch({
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
  })
  t.after(() => browser.close())
  const page = await browser.newPage({ viewport: { width: 1280, height: 840 } })
  const errors = []
  page.on("pageerror", (e) => errors.push(e.message))
  page.setDefaultTimeout(12_000)
  const click = (name) => page.getByRole("button", { name, exact: true }).click()
  await page.goto(url)
  await page.getByText("登入 Cloudflare", { exact: true }).waitFor()
  await page.waitForFunction(() => !document.querySelector("button.primary:disabled"))
  assert.equal(new URL(page.url()).hash, "")
  await page.screenshot({ path: ".wrangler/personal-start.png", fullPage: true })
  await click("登入 Cloudflare")
  await click("讀取帳號子網域")
  await page.getByLabel(/新增帳號的/).fill("teacher-demo")
  await click("檢查名稱與設定")
  const deploy = page.getByRole("button", { name: "確認部署", exact: true })
  await deploy.waitFor()
  assert.equal(await page.getByTestId("instance").count(), 0)
  assert.equal(await deploy.isEnabled(), false)
  assert.deepEqual(verified, [])
  assert.ok(!calls.some((c) => c.method === "PUT"))
  await page.reload()
  await page.getByRole("checkbox").check()
  await page.setViewportSize({ width: 390, height: 844 })
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth))
  await deploy.click()
  await page.getByText("你的 MyLink 已就緒").waitFor()
  assert.deepEqual(verified, [["https://mylink-personal.teacher-demo.workers.dev"]])
  assert.equal(await page.getByTestId("instance").count(), 0)
  assert.ok(calls.some((c) => c.args?.some((a) => /^PERSONAL_INSTANCE:[a-f0-9-]{36}$/.test(a))))
  assert.equal(
    await page.getByRole("link", { name: "開啟我的 MyLink" }).getAttribute("href"),
    "https://mylink-personal.teacher-demo.workers.dev",
  )
  assert.equal(calls.filter((c) => c.method === "PUT").length, 1)
  assert.equal(calls.find((c) => c.args?.[0] === "deploy" && !c.args.includes("--dry-run")).account, id)
  assert.equal(
    await page
      .locator("body")
      .innerText()
      .then((s) => s.includes("not-a-real-token")),
    false,
  )
  assert.deepEqual(errors, [])
})
