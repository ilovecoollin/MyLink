import { createServer } from "node:http"
import { readFile } from "node:fs/promises"
import { randomBytes } from "node:crypto"
import { join } from "node:path"
import { makeCloud, planFor, root, SetupError, validateLabel } from "./cloudflare.mjs"
import { authorize } from "./authorization.mjs"

// Only the wizard process knows the confirmed deployment target. No CLI flags,
// file paths, account tokens or API origins come from the browser.
export function newSession(cloud, loginTimeout = 120_000) {
  let accounts = [],
    account,
    domain,
    plan,
    status = "就緒",
    busy = false,
    result,
    login,
    loginMessage
  const report = (message) => {
    status = message
  }
  const view = () => ({
    accounts,
    account,
    domain,
    busy: busy || !!login,
    loginId: login?.id,
    loginMessage,
    status,
    result,
    plan: plan && {
      name: plan.name,
      url: plan.url,
      activation: plan.activation,
      instance: plan.instance,
      update: Boolean(plan.update),
      createDomain: plan.createDomain,
      subdomain: plan.subdomain,
    },
  })
  function cancelLogin() {
    login?.cancel()
  }
  async function command(action, data = {}) {
    if (action === "state") return view()
    if (action === "cancel-login") {
      if (login && data.loginId === login.id) cancelLogin()
      return view()
    }
    if (busy || login) throw new SetupError("前一個操作還在執行中。")
    if (result && action !== "verify") throw new SetupError("部署已送出，請先檢查服務。")
    loginMessage = undefined
    if (action === "login") {
      account = domain = plan = undefined
      accounts = []
      report("請在 Cloudflare 網頁完成授權")
      login = authorize(cloud, loginTimeout, (list, message) => {
        login = undefined
        accounts = list
        loginMessage = message
        report(message || "已讀取帳號")
      })
      return view()
    }
    busy = true
    try {
      if (action === "dry") {
        report("正在本機檢查網站和 Worker 設定")
        await cloud.check(planFor("0".repeat(32), "mylink-personal", "demo", false))
        report("演練通過，未上傳任何內容")
      } else if (action === "accounts") {
        account = domain = plan = undefined
        accounts = []
        report("正在確認 MyLink 專用登入")
        accounts = await cloud.accounts()
        report(accounts.length ? "已讀取帳號" : "請登入 Cloudflare")
      } else if (action === "select") {
        const selected = accounts.find((a) => a.id === data.account)
        if (!selected) throw new SetupError("請選擇清單中的帳號。")
        plan = account = domain = undefined
        report("檢查此帳號的 workers.dev 子網域")
        domain = await cloud.domain(selected.id)
        account = selected.id
        report("請選擇服務名稱")
      } else if (action === "upgrade") {
        if (!account || !domain) throw new SetupError("請選擇原服務所在的帳號。")
        plan = undefined
        report("核對既有 MyLink Personal 與資料庫")
        plan = await cloud.existing(account, data.name, domain)
        report("請確認要更新的服務網址與帳號")
      } else if (action === "prepare") {
        if (!account) throw new SetupError("請先選擇帳號。")
        plan = undefined
        report("檢查是否有同名的 Worker")
        const proposal = planFor(account, validateLabel(data.name), domain ?? data.subdomain, domain === null)
        await cloud.preflight(proposal)
        plan = proposal
        report("請核對網址並保存啟用碼")
      } else if (action === "back") {
        plan = undefined
        report("請重新設定服務名稱")
      } else if (action === "publish") {
        if (
          !plan ||
          data.instance !== plan.instance ||
          data.confirm !== true ||
          Boolean(plan.update) !== (data.update === true)
        )
          throw new SetupError("請先確認本次的服務網址及啟用碼。")
        result = await cloud.publish(plan, report)
        report(result.verified ? "個人服務已就緒" : "服務尚未通過驗證")
      } else if (action === "verify" && plan && result) {
        report("再次確認剛剛部署的服務")
        result = { ...result, ...(await cloud.verify(plan)) }
        report(result.verified ? "個人服務已就緒" : "服務尚未通過驗證")
      } else throw new SetupError("無效的操作，請重新載入精靈。")
    } catch (e) {
      status = "操作未完成"
      throw e
    } finally {
      busy = false
    }
    return view()
  }
  return { command, cancelLogin, canClose: () => !busy }
}

const contentTypes = {
  html: "text/html; charset=utf-8",
  js: "text/javascript; charset=utf-8",
  css: "text/css; charset=utf-8",
  svg: "image/svg+xml",
}
export async function startSetup({ cloud = makeCloud(), timeout = 30 * 60_000, loginTimeout, onVerified } = {}) {
  const key = randomBytes(32).toString("base64url")
  const session = newSession(cloud, loginTimeout)
  let timer, host
  let stopped = false
  const stop = () => {
    if (stopped) return
    stopped = true
    clearTimeout(timer)
    session.cancelLogin()
    server.close()
    server.closeIdleConnections()
  }
  function renew() {
    clearTimeout(timer)
    timer = setTimeout(stop, timeout)
    timer.unref()
  }
  const server = createServer(async (req, res) => {
    res.setHeader("Cache-Control", "no-store")
    res.setHeader("Referrer-Policy", "no-referrer")
    res.setHeader("X-Content-Type-Options", "nosniff")
    res.setHeader(
      "Content-Security-Policy",
      "default-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
    )
    const reply = (code, body) => {
      res.writeHead(code, { "Content-Type": "application/json; charset=utf-8" })
      res.end(JSON.stringify(body))
    }
    try {
      if (req.headers.host !== host) return reply(403, { error: "無效的本機網址。" })
      const path = req.url
      if (req.method === "GET" && /^\/(?:assets\/[A-Za-z0-9_-]+\.(?:js|css)|mark\.svg)?$/.test(path)) {
        const file = path === "/" ? "index.html" : path.slice(1)
        const bytes = await readFile(
          path === "/mark.svg" ? join(root, "public", file) : join(root, ".wrangler", "setup-ui", file),
        )
        res.writeHead(200, { "Content-Type": contentTypes[file.split(".").at(-1)] })
        return res.end(bytes)
      }
      if (
        req.method !== "POST" ||
        !path.startsWith("/setup/") ||
        req.headers.origin !== "http://" + host ||
        req.headers["x-mylink-session"] !== key ||
        req.headers["content-type"] !== "application/json"
      )
        return reply(403, { error: "請使用部署精靈啟動時提供的完整網址。" })
      let body = ""
      for await (const chunk of req) {
        if (body.length + chunk.length > 2048) return reply(413, { error: "資料過長。" })
        body += chunk
      }
      const data = JSON.parse(body)
      if (!data || Array.isArray(data) || typeof data !== "object")
        return reply(400, { error: "資料格式有誤。" })
      if (stopped) return reply(410, { error: "部署精靈已關閉。" })
      renew()
      const action = path.slice(7)
      if (action === "close") {
        if (!session.canClose()) return reply(409, { error: "請等操作完成後再關閉。" })
        reply(200, { closed: true })
        return stop()
      }
      const state = await session.command(action, data)
      if ((action === "publish" || action === "verify") && state.result?.verified)
        onVerified?.(state.plan.url)
      reply(200, state)
    } catch (e) {
      // Arbitrary API errors can contain credentials. Only send curated messages.
      reply(400, { error: e instanceof SetupError ? e.message : "未能完成操作。請檢查本機設定後重試。" })
    }
  })
  await new Promise((resolve, reject) => server.once("error", reject).listen(0, "127.0.0.1", resolve))
  host = "127.0.0.1:" + server.address().port
  renew()
  return { url: "http://" + host + "/#" + key, stop }
}
