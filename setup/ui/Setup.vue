<script setup>
import { computed, ref, onMounted } from "vue"
import {
  ArrowRight,
  Check,
  Cloud,
  ShieldCheck,
  ChevronLeft,
  LoaderCircle,
  MonitorCheck,
  ExternalLink,
  Copy,
  LockKeyhole,
  Globe,
  RotateCw,
  Power,
} from "@lucide/vue"

const key = location.hash.slice(1) || sessionStorage.getItem("setup")
if (key) sessionStorage.setItem("setup", key)
history.replaceState(null, "", "/")
const data = ref({ accounts: [] })
const pending = ref(""),
  error = ref(""),
  progress = ref(""),
  dryDone = ref(false),
  closed = ref(false)
const selected = ref(""),
  worker = ref("mylink-personal"),
  base = ref("")
const agreement = ref(false),
  copied = ref(""),
  editing = ref(false)
const step = computed(() =>
  data.value.result ? 4 : data.value.plan ? 3 : data.value.accounts.length && !editing.value ? 2 : 1,
)
const profile = computed(() => data.value.accounts.find((a) => a.id === selected.value))
const target = computed(
  () =>
    data.value.plan?.url ||
    `https://${worker.value || "服務名稱"}.${data.value.domain || base.value || "子網域"}.workers.dev`,
)
const steps = ["登入帳號", "設定網址", "確認部署", "取得服務"]
const failed = computed(() => data.value.result && !data.value.result.verified)
const isReady = computed(() => data.value.result?.verified)
const waitingLogin = computed(() => !!data.value.loginId && !["cancel-login", "close"].includes(pending.value))
let operation = 0
async function request(action, input = {}) {
  const response = await fetch("/setup/" + action, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-MyLink-Session": key || "" },
    body: JSON.stringify(input),
    signal: ["login", "state", "cancel-login", "close"].includes(action) ? AbortSignal.timeout(8000) : undefined,
  })
  const body = await response.json()
  if (!response.ok) throw new Error(body.error)
  return body
}
async function act(action, input = {}) {
  if (pending.value && !(waitingLogin.value && ["cancel-login", "close"].includes(action))) return
  const current = ++operation
  error.value = copied.value = ""
  pending.value = action
  progress.value = action === "close" ? "正在關閉精靈…" : action === "cancel-login" ? "正在取消登入…" : "處理中…"
  if (action === "dry") dryDone.value = false
  let poll
  if (!["login", "state", "cancel-login", "close"].includes(action)) {
    poll = window.setInterval(async () => {
      try {
        const state = await request("state")
        if (current === operation) progress.value = state.status
      } catch {}
    }, 850)
  }
  try {
    let result = await request(action, input)
    while (current === operation && result.busy) {
      progress.value = result.status
      if (result.loginId) data.value = result
      await new Promise((resolve) => setTimeout(resolve, result.loginId ? 500 : 1000))
      if (current !== operation) return
      result = await request("state")
    }
    if (current !== operation) return
    if (result.closed) {
      sessionStorage.removeItem("setup")
      closed.value = true
      data.value = { accounts: [] }
      return
    }
    data.value = result
    if (action === "dry") dryDone.value = true
    if (action !== "dry" && action !== "back") {
      editing.value = false
      selected.value = result.account || result.accounts[0]?.id || ""
    }
    if (action === "accounts" || action === "login" || action === "select") base.value = ""
    if (action === "prepare" || action === "upgrade") agreement.value = false
  } catch (e) {
    if (current !== operation) return
    error.value =
      e instanceof TypeError || e.name === "TimeoutError"
        ? "無法連上本機精靈。請從 MyLink 重新開啟部署精靈，並保持程式開啟。"
        : e.message
    try {
      const state = await request("state")
      if (current === operation) data.value = state
    } catch {}
  } finally {
    window.clearInterval(poll)
    if (current === operation) pending.value = ""
  }
}
function changeAccount() {
  editing.value = true
  error.value = ""
}
async function copy(item, value) {
  try {
    await navigator.clipboard.writeText(value)
    copied.value = item
  } catch {
    error.value = "無法自動複製，請手動選取文字並複製。"
  }
}
onMounted(() => act("state"))
</script>

<template>
  <header>
    <div class="wrap top">
      <div class="brand">
        <img src="/mark.svg" alt="" width="38" height="38" />MyLink <span>Personal</span>
      </div>
      <button v-if="!closed" class="quiet" :disabled="!!pending && !waitingLogin" @click="act('close')">
        <Power />關閉精靈
      </button>
    </div>
  </header>
  <main class="wrap">
    <div v-if="closed" class="done">
      <Check />
      <h1>部署精靈已關閉</h1>
      <p>現在可以關閉這個分頁。</p>
    </div>
    <template v-else>
      <aside>
        <div class="eyebrow"><Cloud />CLOUDFLARE</div>
        <h1>建立個人雲端</h1>
        <p>讓家中和學校的電腦連到你自己的 MyLink 服務。</p>
        <ol>
          <li v-for="(s, i) in steps" :key="s" :class="{ past: i + 1 < step, active: i + 1 === step }">
            <span
              ><Check v-if="i + 1 < step" /><template v-else>{{ i + 1 }}</template></span
            >{{ s }}
          </li>
        </ol>
        <small><LockKeyhole />部署精靈只在這台電腦上執行</small>
      </aside>
      <section>
        <div class="count">步驟 {{ step }} / 4</div>
        <template v-if="step === 1">
          <h2>連結 Cloudflare 帳號</h2>
          <p>
            透過 Cloudflare 官方頁面授權 MyLink 管理 Workers。這個登入設定會與既有的 Wrangler 帳號分開保存。
          </p>
          <div class="features">
            <div>
              <Globe />
              <div>
                <b>專屬服務網址</b>
                <p>使用 workers.dev，不必另買網域。</p>
              </div>
            </div>
            <div>
              <ShieldCheck />
              <div>
                <b>獨立的裝置清單</b>
                <p>裝置資料保存在你的 Cloudflare 帳號。遠端控制會透過你的 Worker 中繼加密的畫面和操作資料，使用帳號額度。</p>
              </div>
            </div>
          </div>
          <div v-if="waitingLogin" class="progress" role="status">
            <LoaderCircle />
            <span>請在 Cloudflare 網頁完成授權。若已離開登入頁，可取消登入後再試。等待上限為 2 分鐘。</span>
          </div>
          <button v-if="waitingLogin" class="secondary" @click="act('cancel-login', { loginId: data.loginId })">
            取消登入
          </button>
          <button v-else class="primary" :disabled="!!pending" @click="act('login')">
            {{ editing ? "切換 Cloudflare 登入" : "登入 Cloudflare" }}<ArrowRight />
          </button>
          <button class="secondary" :disabled="!!pending" @click="act('accounts')">
            使用 MyLink 已儲存的登入
          </button>
          <div class="links">
            <a href="https://dash.cloudflare.com/sign-up" target="_blank" rel="noreferrer"
              >免費註冊 Cloudflare <ExternalLink
            /></a>
            <button class="quiet" :disabled="!!pending" @click="act('dry')">
              <MonitorCheck />只做本機演練
            </button>
          </div>
          <div v-if="!pending && !error && data.loginMessage" class="notice" role="status">
            {{ data.loginMessage }}
          </div>
          <div v-else-if="!pending && dryDone" class="success" role="status">
            <Check />本機演練通過，沒有上傳或建立雲端資源。
          </div>
          <div v-else-if="!pending && !error && data.status === '請登入 Cloudflare'" class="notice">
            目前沒有 MyLink 專用登入，請先登入 Cloudflare。
          </div>
        </template>
        <template v-if="step === 2">
          <h2>設定服務網址</h2>
          <p>建立新服務遇到同名 Worker 會停止。已啟用的個人服務請輸入原名稱並選「檢查既有服務更新」。</p>
          <label
            >Cloudflare 帳號
            <select v-model="selected" :disabled="!!pending" @change="base = ''">
              <option v-for="a in data.accounts" :key="a.id" :value="a.id">
                {{ a.name }} · {{ a.id.slice(-6) }}
              </option>
            </select>
          </label>
          <form
            v-if="data.account === selected"
            @submit.prevent="act('prepare', { name: worker, subdomain: base })"
          >
            <label v-if="data.domain === null"
              >新增帳號的 workers.dev 子網域
              <input
                v-model.trim="base"
                placeholder="例如 wang-teacher"
                required
                maxlength="63"
                autocapitalize="off"
                spellcheck="false"
              />
              <small>此帳號還沒有子網域。確認部署時才會建立，之後其他 Workers 也能使用。</small>
            </label>
            <label
              >Worker 服務名稱<input
                v-model.trim="worker"
                maxlength="63"
                required
                spellcheck="false"
                autocapitalize="off"
            /></label>
            <div class="notice address">{{ target }}</div>
            <button class="primary" :disabled="!!pending">檢查名稱與設定<ArrowRight /></button>
            <button
              v-if="data.domain"
              type="button"
              class="quiet"
              :disabled="!!pending"
              @click="act('upgrade', { name: worker })"
            >
              檢查既有服務更新
            </button>
          </form>
          <button
            v-else
            class="primary"
            :disabled="!!pending || !selected"
            @click="act('select', { account: selected })"
          >
            讀取帳號子網域 <ArrowRight />
          </button>
          <button class="quiet" :disabled="!!pending" @click="changeAccount"><ChevronLeft />返回登入</button>
        </template>
        <template v-if="step === 3 || step === 4">
          <h2>
            {{
              step === 3
                ? data.plan.update
                  ? "確認更新至 v0.2.47"
                  : "確認並保存啟用碼"
                : failed
                  ? "尚未確認服務狀態"
                  : "你的 MyLink 已就緒"
            }}
          </h2>
          <p>
            {{
              step === 3
                ? data.plan.update
                  ? "此次將替換現有網站和 Worker 程式，沿用原資料庫與裝置。請核對帳號和網址。"
                  : "部署後，登入頁會公開在以下網址。請核對帳號與網址，只有持有啟用碼的人才能建立第一個帳號。"
                : failed
                  ? "請稍後重試驗證。此操作不會重新上傳。"
                  : "服務、資料庫與首頁已通過檢查。"
            }}
          </p>
          <div class="summary">
            <small>Cloudflare 帳號</small>
            <b>{{ profile?.name }} · {{ data.account.slice(-6) }}</b>
            <small>服務網址</small>
            <div class="line">
              <code>{{ target }}</code><button
                class="quiet"
                title="複製服務網址"
                aria-label="複製服務網址"
                @click="copy('url', target)"
              >
                <Check v-if="copied === 'url'" /><Copy v-else />
              </button>
            </div>
            <small>新電腦登入信箱</small>
            <b>{{ profile?.email }}</b>
            <p>
              請先到 Cloudflare 的「運算 → 電子郵件服務 → Email Routing → Destination
              Addresses」驗證此收件地址，再使用 Email 登入。
            </p>
            <template v-if="!data.plan.update && data.result?.registration !== false">
              <small>一次性啟用碼</small>
              <div class="line">
                <code>{{ data.plan.activation }}</code><button
                  class="quiet"
                  title="複製啟用碼"
                  aria-label="複製啟用碼"
                  @click="copy('code', data.plan.activation)"
                >
                  <Check v-if="copied === 'code'" /><Copy v-else />
                </button>
              </div>
            </template>
          </div>
          <template v-if="step === 3">
            <p class="notice">新版 Windows 程式使用已登入的裝置連線，由被控端決定是否開放遠端操作。遠端連線會使用此帳號的 Worker 流量與請求額度。</p>
            <p v-if="data.plan.createDomain" class="notice">
              將為此 Cloudflare 帳號建立 {{ data.plan.subdomain }}.workers.dev 子網域。
            </p>
            <label class="consent"
              ><input type="checkbox" :disabled="!!pending" v-model="agreement" />{{
                data.plan.update
                  ? "我已核對原服務，同意以 v0.2.47 更新此網站和 Worker。"
                  : "我已保存啟用碼，同意在此帳號上傳網站並建立 Worker 與資料庫。"
              }}</label
            >
            <button
              class="primary"
              :disabled="!!pending || !agreement"
              @click="
                act('publish', { instance: data.plan.instance, confirm: agreement, update: data.plan.update })
              "
            >
              {{ data.plan.update ? "確認更新" : "確認部署" }} <Cloud />
            </button>
            <button class="quiet" :disabled="!!pending" @click="act('back')"><ChevronLeft />修改設定</button>
          </template>
          <template v-else-if="isReady">
            <p v-if="data.result.registration">
              回到 Windows 版
              MyLink，確認網址（若空白請貼上），按「檢查網址」，再選「首次啟用」。也可在網站選「建立帳號」。兩種方式擇一，請保存管理者登入金鑰。
            </p>
            <p v-else>已完成第一次啟用。請在新電腦填入相同服務網址，選擇「Email 登入」，再到信箱確認。</p>
            <a class="primary" :href="target" target="_blank" rel="noreferrer"
              >開啟我的 MyLink <ExternalLink
            /></a>
          </template>
          <template v-else>
            <p class="warn" v-if="!data.result.completed">
              Wrangler 未回報上傳成功。請先到 Cloudflare 控制台檢查 Workers &
              Pages，確認服務是否已建立及授權是否完整。
            </p>
            <button class="primary" :disabled="!!pending" @click="act('verify')">
              <RotateCw />重新驗證服務
            </button>
            <a href="https://dash.cloudflare.com/" rel="noreferrer" target="_blank"
              >前往 Cloudflare 控制台 <ExternalLink
            /></a>
          </template>
        </template>
        <div class="progress" role="status" v-if="pending && !waitingLogin"><LoaderCircle />{{ progress }}</div>
        <div class="warn" role="alert" v-if="error">{{ error }}</div>
      </section>
    </template>
  </main>
  <footer>MyLink Personal · v0.2.47 <span>雲端部署精靈</span></footer>
</template>
