import { execFile } from "node:child_process"
import { access } from "node:fs/promises"
import { fileURLToPath } from "node:url"
import { promisify } from "node:util"
import { homedir } from "node:os"
import { join } from "node:path"
import { createHash, randomBytes, randomUUID } from "node:crypto"

export const root = fileURLToPath(new URL("../", import.meta.url))
const run = promisify(execFile)
const accountId = /^[a-f0-9]{32}$/
const dnsLabel = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/
const cloudOrigin = "https://api.cloudflare.com/client/v4"
const assetDir = ".wrangler/personal-app"
const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

export class SetupError extends Error {}
export function validateLabel(value) {
  if (typeof value !== "string" || !dnsLabel.test(value)) {
    throw new SetupError("名稱限 1 至 63 個小寫英文字母、數字或連字號，開頭與結尾不可用連字號。")
  }
  return value
}

async function cli(args, account, timeout = 90_000, signal) {
  // Spawn the locally pinned Wrangler directly. Never relay its output or
  // exception object to a browser, as credentials can appear in either.
  const env = {
    ...process.env,
    npm_config_prefix: root,
    WRANGLER_HIDE_BANNER: "true",
    WRANGLER_SEND_METRICS: "false",
    WRANGLER_SEND_ERROR_REPORTS: "false",
    NO_COLOR: "1",
  }
  // Never replace the user's normal CLI profile or inherit a different project's token.
  for (const key of Object.keys(env)) if (/^(CLOUDFLARE_|CF_|WRANGLER_AUTH_)/i.test(key)) delete env[key]
  const ownDir = join(process.env.LOCALAPPDATA || join(homedir(), ".config"), "MyLink", "Personal")
  Object.assign(env, {
    HOME: ownDir,
    USERPROFILE: ownDir,
    XDG_CONFIG_HOME: ownDir,
    CLOUDFLARE_LOAD_DEV_VARS_FROM_DOT_ENV: "false",
  })
  if (account) env.CLOUDFLARE_ACCOUNT_ID = account
  const { stdout } = await run(
    process.execPath,
    // The bin shim spawns a second Node process. Run the pinned CLI directly
    // so aborting login also stops the process listening for the OAuth callback.
    ["--no-warnings", "node_modules/wrangler/wrangler-dist/cli.js", ...args, "--env-file", "setup/isolated.env"],
    { cwd: root, env, windowsHide: true, timeout, signal, maxBuffer: 4_000_000 },
  )
  return stdout
}

export function planFor(account, name, subdomain, createDomain) {
  if (typeof account !== "string" || !accountId.test(account))
    throw new SetupError("請重新選擇 Cloudflare 帳號。")
  validateLabel(name)
  validateLabel(subdomain)
  return {
    account,
    name,
    subdomain,
    createDomain,
    url: `https://${name}.${subdomain}.workers.dev`,
    instance: randomUUID(),
    activation: "mlp_" + randomBytes(32).toString("base64url"),
  }
}

export function deployArgs(plan, dry) {
  // Deploy only the verifier. The owner later supplies the code over HTTPS.
  const vars = plan.update
    ? ["--keep-vars"]
    : [
        "--var",
        `PERSONAL_INSTANCE:${plan.instance}`,
        "--var",
        `ACTIVATION_HASH:${createHash("sha256").update(plan.activation).digest("hex")}`,
      ]
  // Optional, explicitly attested legacy devices, supplied only by the deployer.
  // The browser wizard never receives or constructs this value.
  if (plan.update && plan.approvedDevices) {
    const ids = plan.approvedDevices
    if (!Array.isArray(ids) || !ids.length || ids.length > 64 ||
        !ids.every(id => typeof id === "string" && /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/.test(id)))
      throw new SetupError("舊版裝置清單格式錯誤。")
    const approval = [plan.instance, Date.now(), ...ids].join(",")
    vars.push("--define", "MYLINK_APPROVED_DEVICES:" + JSON.stringify(approval))
  }
  if (plan.emailHash)
    vars.push(
      "--var",
      "LOGIN_EMAIL_HASH:" + plan.emailHash,
      "--var",
      "LOGIN_HOST:" + new URL(plan.url).hostname,
    )
  return [
    "deploy",
    "--config",
    "wrangler.jsonc",
    "--name",
    plan.name,
    "--no-autoconfig",
    "--strict",
    "--assets",
    assetDir,
    ...vars,
    ...(dry ? ["--dry-run"] : []),
  ]
}

export function makeCloud({ invoke = cli, request = fetch, wait = pause, prebuilt = false } = {}) {
  const identities = new Map()
  function bindEmail(plan) {
    const email = identities.get(plan.account)
    if (!email) throw new SetupError("請以部署者的 Cloudflare 帳號重新登入，以綁定登入信箱。")
    return {
      ...plan,
      emailHash: createHash("sha256")
        .update(plan.instance + ":" + email)
        .digest("hex"),
    }
  }
  async function accounts(signal) {
    identities.clear()
    let info
    try {
      info = JSON.parse(await invoke(["whoami", "--json"], undefined, undefined, signal))
      signal?.throwIfAborted()
    } catch (e) {
      if (
        /not logged in|not authenticated|no credentials|not currently logged|"loggedIn":\s*false/i.test(
          String(e.stdout ?? "") + String(e.stderr ?? ""),
        )
      )
        return []
      throw new SetupError("無法讀取 Cloudflare 帳號。請檢查網路，或重新登入 Wrangler。")
    }
    if (!info.loggedIn) return []
    if (info.authType === "API Key") throw new SetupError("請使用瀏覽器登入，勿使用全域 API 金鑰。")
    if (
      info.authType === "OAuth Token" &&
      Array.isArray(info.tokenPermissions) &&
      !info.tokenPermissions.some((value) => ["workers_scripts:write", "workers:write"].includes(value))
    )
      throw new SetupError("這個登入沒有管理 Workers 的權限，請重新登入 Cloudflare 並確認授權。")
    const valid = info.accounts?.filter((a) => accountId.test(a.id)) ?? []
    if (!valid.length) throw new SetupError("找不到可使用的帳號，請先在 Cloudflare 建立帳號或確認權限。")
    const email = info.email?.trim().toLowerCase()
    if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email || "") || info.authType !== "OAuth Token")
      throw new SetupError("無法確認部署者的 Email，請重新登入 Cloudflare。")
    for (const entry of valid) identities.set(entry.id, email)
    return valid.map(({ id, name }) => ({ id, name, email }))
  }
  async function login(signal) {
    identities.clear()
    try {
      await invoke(
        [
          "login",
          "--browser",
          "--use-keyring",
          "--scopes",
          "account:read",
          "user:read",
          "workers_scripts:write",
        ],
        undefined,
        120_000,
        signal,
      )
    } catch {
      throw new SetupError("Cloudflare 授權未完成。請重新按「登入 Cloudflare」再試一次。")
    }
    signal?.throwIfAborted()
    return accounts(signal)
  }

  // The bearer is used only in this local process against the official API.
  // Do not follow redirects, accept an API base URL from the UI, or log responses.
  async function cloud(account, path, body) {
    if (!accountId.test(account)) throw new SetupError("帳號格式錯誤。")
    let auth
    try {
      auth = JSON.parse(await invoke(["auth", "token", "--json"], account))
    } catch {
      throw new SetupError("Cloudflare 授權失效，請重新登入。")
    }
    if (!["oauth", "api_token"].includes(auth.type) || !auth.token)
      throw new SetupError("請使用 Wrangler 的瀏覽器登入。")
    let res, data
    try {
      res = await request(`${cloudOrigin}/accounts/${account}/workers/${path}`, {
        method: body ? "PUT" : "GET",
        headers: { Authorization: `Bearer ${auth.token}`, "Content-Type": "application/json" },
        body: body ? JSON.stringify(body) : undefined,
        redirect: "error",
        signal: AbortSignal.timeout(18_000),
      })
      data = await res.json()
    } catch {
      throw new SetupError("無法連線至 Cloudflare API，請確認網路後再試。")
    }
    if (res.ok && data.success === true && data.result) return data.result
    const code = data.errors?.[0]?.code
    if (!body && res.status === 404 && (code === 10007 || (path !== "subdomain" && code === 10090)))
      return null
    if (code === 10031) throw new SetupError("此 workers.dev 子網域已有人使用，請換一個名稱。")
    if ([401, 403].includes(res.status))
      throw new SetupError("Cloudflare 權限不足，請確認已登入正確的帳號且能管理 Workers。")
    throw new SetupError(
      `Cloudflare 未能完成檢查或設定（${Number(code) || res.status}）。請到控制台確認後重試。`,
    )
  }

  async function domain(account) {
    const result = await cloud(account, "subdomain")
    return result === null ? null : validateLabel(result.subdomain)
  }
  async function vacant(account, name) {
    const found = await cloud(account, `scripts/${validateLabel(name)}/settings`)
    if (found !== null) throw new SetupError("此帳號已有同名 Worker。為保留既有資料，請換一個名稱。")
  }
  // Only explicitly requested upgrades can replace a standard Personal service.
  async function existing(account, name, subdomain) {
    validateLabel(name)
    validateLabel(subdomain)
    if ((await domain(account)) !== subdomain) throw new SetupError("子網域已更改，請重新選擇帳號。")
    const settings = await cloud(account, `scripts/${name}/settings`)
    const bindings = settings?.bindings
    if (!Array.isArray(bindings)) throw new SetupError("找不到既有服務，未執行更新。")
    const variable = (key) => bindings.find((b) => b.name === key && b.type === "plain_text")?.text
    const instance = variable("PERSONAL_INSTANCE")
    const verifier = variable("ACTIVATION_HASH")
    const registry = bindings.find((b) => b.name === "REGISTRY" && b.type === "durable_object_namespace")
    if (
      !/^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/.test(instance) ||
      !/^[a-f0-9]{64}$/.test(verifier) ||
      registry?.class_name !== "Registry" ||
      (registry.script_name && registry.script_name !== name) ||
      !registry.namespace_id ||
      bindings.some(
        (b) =>
          ![
            "PERSONAL_INSTANCE",
            "ACTIVATION_HASH",
            "REGISTRY",
            "AUTH_LIMIT",
            "OWNER_MAIL",
            "LOGIN_EMAIL_HASH",
            "LOGIN_HOST",
          ].includes(b.name),
      )
    )
      throw new SetupError("無法確認為標準 MyLink Personal 服務或資料庫，已停止更新。")
    const url = `https://${name}.${subdomain}.workers.dev`
    const previous = bindings.find((b) => b.name === "LOGIN_EMAIL_HASH")
    if (previous && variable("LOGIN_EMAIL_HASH") !== bindEmail({ account, instance }).emailHash)
      throw new SetupError("請使用原部署者的 Cloudflare Email 更新此服務。")
    let config
    try {
      const res = await request(url + "/api/config", {
        redirect: "error",
        cache: "no-store",
        signal: AbortSignal.timeout(8000),
      })
      if (res.ok) config = await res.json()
    } catch {
      /* unavailable deployments cannot be updated through this flow */
    }
    if (
      config?.product !== "mylink-personal" ||
      config.protocol !== 1 ||
      config.instance !== instance ||
      config.registration !== false ||
      (config.collaboration !== undefined && config.collaboration !== 1)
    )
      throw new SetupError("服務未啟用、版本不相容或識別碼不符，請先檢查原服務。")
    return {
      account,
      name,
      subdomain,
      url,
      instance,
      update: true,
      createDomain: false,
      namespace: registry.namespace_id,
      verifier,
    }
  }
  async function preflight(plan) {
    if (plan.update) {
      const current = await existing(plan.account, plan.name, plan.subdomain)
      if (
        current.instance !== plan.instance ||
        current.namespace !== plan.namespace ||
        current.verifier !== plan.verifier
      )
        throw new SetupError("預覽後服務或資料庫已變更，停止更新。")
      return current.subdomain
    }
    const actual = await domain(plan.account)
    if (actual !== plan.subdomain && !(plan.createDomain && actual === null))
      throw new SetupError("帳號的子網域已改變，請重新選取帳號以核對網址。")
    await vacant(plan.account, plan.name)
    return actual
  }
  async function build() {
    if (prebuilt) {
      try {
        await access(join(root, assetDir, "index.html"))
        await access(join(root, "worker", "index.ts"))
        return
      } catch {
        throw new SetupError("部署檔案不完整，請關閉 MyLink，再使用完整安裝檔修復部署精靈。")
      }
    }
    try {
      await run(process.execPath, ["node_modules/vite/bin/vite.js", "build", "--outDir", assetDir], {
        cwd: root,
        windowsHide: true,
        timeout: 90_000,
      })
    } catch {
      throw new SetupError("網頁建置失敗。請確認已安裝 Node.js 24、已執行 npm ci，並檢查專案檔案。")
    }
  }
  async function check(plan) {
    await build()
    try {
      await invoke(deployArgs(plan, true))
    } catch {
      throw new SetupError("Wrangler 無法完成本機演練。請檢查 wrangler.jsonc、相依套件及建置結果。")
    }
  }
  async function verify(plan) {
    for (let attempt = 0; attempt < 7; attempt++) {
      if (attempt) await wait(Math.min(1500 * attempt, 5000))
      try {
        const res = await request(plan.url + "/api/config", {
          redirect: "error",
          cache: "no-store",
          signal: AbortSignal.timeout(5500),
        })
        if (!res.ok) continue
        const config = await res.json()
        if (
          config.product === "mylink-personal" &&
          config.protocol === 1 &&
          config.instance === plan.instance &&
          config.collaboration === 1 &&
          config.emailLogin === true &&
          config.quality === 1 &&
          config.liveRename === true &&
          config.nameEvents === true &&
          config.desktop === 1 &&
          config.deviceControl === 1 &&
          (!plan.update || config.registration === false)
        ) {
          const page = await request(plan.url + "/", { redirect: "error", signal: AbortSignal.timeout(5500) })
          if (page.ok && (await page.text()).includes('id="app"'))
            return { verified: true, registration: config.registration }
        }
      } catch {
        /* workers.dev and TLS provisioning can lag the upload */
      }
    }
    return { verified: false }
  }
  async function publish(plan, progress) {
    plan = bindEmail(plan)
    progress("檢查個人版網站和部署設定")
    await check(plan)
    progress(plan.update ? "再次核對既有服務和資料庫" : "重新核對子網域及 Worker 名稱")
    const current = await preflight(plan)
    await accounts()
    if (bindEmail(plan).emailHash !== plan.emailHash) throw new SetupError("登入信箱已變更，請重新設定。")
    if (current === null) {
      progress("建立您確認的 workers.dev 子網域")
      const data = await cloud(plan.account, "subdomain", { subdomain: plan.subdomain })
      if (data.subdomain !== plan.subdomain) throw new SetupError("子網域與確認的名稱不同，已停止部署。")
      await vacant(plan.account, plan.name)
    }
    progress(plan.update ? "更新網站與 Worker，沿用原裝置資料庫" : "上傳網站與 Worker，建立裝置資料庫")
    let completed = true
    try {
      await invoke(deployArgs(plan, false), plan.account, 180_000)
    } catch {
      completed = false
    }
    progress("驗證服務網址、識別碼及網站")
    const result = await verify(plan)
    return { ...result, completed }
  }
  return { accounts, login, domain, existing, preflight, check, publish, verify }
}
