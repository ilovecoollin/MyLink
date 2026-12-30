<script setup lang="ts">
import { ref, computed, onMounted, onBeforeUnmount, nextTick } from "vue"
import {
  Monitor,
  Laptop,
  ArrowRight,
  Plus,
  Check,
  Copy,
  LogOut,
  Pencil,
  Trash2,
  CircleHelp,
  X,
  KeyRound,
  ShieldCheck,
  RefreshCw,
  Link2,
  Wifi,
  Users,
} from "@lucide/vue"
import type { Device, Session, Login, Pairing } from "../shared/model"
import { api, ApiError, watchDevices } from "./client"
import Topology from "./Topology.vue"
import Collaboration from "./Collaboration.vue"

type Mode = "email" | "create" | "join" | "login"
type Action = "key" | "pair" | "remove" | "rename" | "help" | "logout"
const titles = computed(() => ({
  ...(config.value?.emailLogin && !config.value.registration
    ? { email: "Email 登入" }
    : { create: "建立帳號" }),
  join: "配對裝置",
  login: "金鑰登入",
}))
const email = ref(""),
  waiting = ref(false)
let cancelRequested = false
const mode = ref<Mode>("create")
const config = ref<{
  local: boolean
  registration: boolean
  signedIn: boolean
  product?: string
  instance?: string
  emailLogin?: boolean
  quality?: number
  nameEvents?: boolean
  collaboration?: number
}>()
const personal = computed(() => config.value?.product === "mylink-personal")
const connecting = ref(true),
  busy = ref(false),
  live = ref(false)
const error = ref(""),
  session = ref<Session>()
const workspace = ref(""),
  name = ref(""),
  kind = ref("desktop")
const invite = ref(""),
  key = ref(""),
  code = ref("")
const modal = ref<HTMLDialogElement>(),
  action = ref<Action>(),
  selection = ref<Device>()
const pairing = ref<Pairing>(),
  ownerKey = ref(""),
  copied = ref(false),
  editName = ref("")
const filter = ref("全部")
const now = ref(Date.now())
let stop: (() => void) | undefined, ticker: number
const current = computed(() => session.value?.devices.find((d) => d.id === session.value?.current))
const devices = computed(() =>
  (session.value?.devices ?? [])
    .filter((d) => {
      return filter.value === "全部" || d.online === (filter.value === "在線")
    })
    .sort(
      (a, b) =>
        Number(b.id === current.value?.id) - Number(a.id === current.value?.id) ||
        Number(b.online) - Number(a.online),
    ),
)
const count = computed(() => session.value?.devices.filter((d) => d.online).length ?? 0)
const remaining = computed(() => Math.max(0, Math.ceil(((pairing.value?.expires ?? 0) - now.value) / 1000)))
const grouped = computed(() => pairing.value?.code.match(/.{4}/g)?.join("-") ?? "")
function ago(t: number) {
  const seconds = Math.floor((now.value - t) / 1000)
  if (seconds < 60) return "剛剛離線"
  if (seconds < 3600) return Math.floor(seconds / 60) + " 分鐘前"
  if (seconds < 86400) return Math.floor(seconds / 3600) + " 小時前"
  return new Date(t).toLocaleDateString("zh-TW")
}
function reset(message = "") {
  stop?.()
  session.value = undefined
  live.value = false
  filter.value = "全部"
  closeModal()
  mode.value = config.value?.emailLogin ? "email" : "login"
  error.value = message
}
async function run(fn: () => Promise<void>) {
  if (busy.value) return
  busy.value = true
  error.value = ""
  try {
    await fn()
  } catch (e) {
    if (e instanceof ApiError && e.status === 401 && session.value) reset(e.message)
    else error.value = e instanceof ApiError ? e.message : "無法連上服務，請確認網路後再試。"
  } finally {
    busy.value = false
  }
}
function enter(data: Login) {
  const { loginKey, ...account } = data
  session.value = account
  if (personal.value && config.value) config.value.registration = false
  key.value = code.value = invite.value = ""
  stop?.()
  stop = watchDevices(
    (list) => {
      if (!session.value) return
      const old = session.value.devices
      session.value.devices = list
      live.value = true
      if (action.value === "pair" && list.some((d) => !old.some((o) => o.id === d.id))) closeModal()
    },
    () => {
      live.value = false
    },
    () => reset("登入已結束，請重新登入或配對。"),
    config.value?.quality === 1,
    config.value?.nameEvents ? config.value.instance : undefined,
  )
  if (loginKey) {
    ownerKey.value = loginKey
    show("key")
  }
}
async function bootstrap() {
  connecting.value = true
  await run(async () => {
    config.value = await api("config")
    if (!config.value?.registration) mode.value = config.value?.emailLogin ? "email" : "login"
    if (!config.value?.signedIn) return
    try {
      enter(await api<Login>("me"))
    } catch (e) {
      if (!(e instanceof ApiError && e.status === 401)) throw e
    }
  })
  connecting.value = false
}
function login() {
  run(async () => {
    const user = { name: name.value, kind: kind.value }
    if (mode.value === "email") {
      const instance = config.value?.instance
      const { claim } = await api<{ claim: string }>("email/start", { ...user, instance, email: email.value })
      const data = { instance, token: claim }
      cancelRequested = false
      waiting.value = true
      try {
        for (;;) {
          await new Promise((resolve) => window.setTimeout(resolve, 3000))
          if (cancelRequested) {
            await api("email/cancel", data)
            return
          }
          const result = await api<Login | { pending: true }>("email/finish", data)
          if ("pending" in result) continue
          email.value = ""
          enter(result)
          return
        }
      } finally {
        waiting.value = false
      }
    }
    const extra =
      mode.value === "create"
        ? { workspace: workspace.value, invite: invite.value }
        : mode.value === "join"
          ? { code: code.value }
          : { key: key.value }
    enter(await api<Login>(mode.value, { ...user, ...extra }))
  })
}
function switchMode(next: Mode) {
  mode.value = next
  key.value = code.value = invite.value = error.value = ""
}
async function show(what: Action, device?: Device) {
  error.value = ""
  selection.value = device
  action.value = what
  if (what === "rename") editName.value = device?.name ?? ""
  await nextTick()
  modal.value?.showModal()
}
function closeModal() {
  modal.value?.close()
  action.value = undefined
  pairing.value = undefined
  copied.value = false
  ownerKey.value = error.value = ""
}
function pair() {
  run(async () => {
    pairing.value = await api<Pairing>("pair", {})
    now.value = Date.now()
    copied.value = false
    if (!action.value) show("pair")
  })
}
function confirmAction() {
  run(async () => {
    if (action.value === "logout") {
      await api("logout", {})
      reset()
      return
    }
    if (action.value === "pair") await api("cancel-pair", {})
    if (action.value === "rename" || action.value === "remove") {
      const result =
        action.value === "rename"
          ? await api<Session>("rename", { name: editName.value })
          : await api<Session>("remove", { id: selection.value?.id })
      if (
        session.value &&
        (result.devices[0]?.nameRevision ?? 0) >= (session.value.devices[0]?.nameRevision ?? 0)
      )
        session.value = result
    }
    closeModal()
  })
}
async function copy(text: string) {
  try {
    await navigator.clipboard.writeText(text)
    copied.value = true
  } catch {
    error.value = "無法自動複製，請手動選取上方文字。"
  }
}
onMounted(() => {
  ticker = window.setInterval(() => (now.value = Date.now()), 1000)
  bootstrap()
})
onBeforeUnmount(() => {
  stop?.()
  clearInterval(ticker)
})
</script>

<template>
  <header>
    <div class="bar">
      <div class="brand"><img src="/mark.svg" alt="" width="37" height="37" />MyLink</div>
      <span class="env" v-if="config">{{
        personal ? "Personal" : config.local ? "本機測試" : "裝置中心"
      }}</span>
      <nav>
        <button class="text" @click="show('help')" aria-label="使用說明">
          <CircleHelp /><span>使用說明</span>
        </button>
        <button v-if="session" class="text" @click="show('logout')" aria-label="登出">
          <LogOut /><span>登出</span>
        </button>
      </nav>
    </div>
  </header>
  <main v-if="connecting || !config" class="loading">
    <span v-if="connecting">正在連線…</span>
    <template v-else
      ><p>{{ error }}</p>
      <button class="primary" @click="bootstrap">重新連線</button></template
    >
  </main>
  <main v-else-if="!session" class="entrance">
    <section class="intro">
      <div class="kicker"><span></span> 裝置中心</div>
      <h1>家裡與學校，<br /><strong>一眼掌握上線狀態。</strong></h1>
      <p v-if="config.emailLogin">
        在自己的電腦輸入部署時使用的 Cloudflare 信箱，再到信中確認登入。無需在兩台電腦間複製配對碼。
      </p>
      <p v-else>在第一台電腦建立帳號，再用一次性配對碼加入其他電腦。兩邊都能即時看到對方。</p>
      <Topology />
    </section>
    <section class="panel access">
      <div class="tabs">
        <button
          v-for="(title, k) in titles"
          :key="k"
          :disabled="busy || (personal && k === 'create' && !config.registration)"
          :aria-pressed="mode === k"
          @click="switchMode(k)"
        >
          {{ title }}
        </button>
      </div>
      <form v-if="waiting" @submit.prevent="cancelRequested = true">
        <h2>請到信箱確認登入</h2>
        <p role="status">
          登入信已寄到 {{ email }}。請在 10 分鐘內開啟信中的連結，核對「{{
            name
          }}」並確認。這台電腦會自動加入。
        </p>
        <button class="primary wide">取消登入</button>
      </form>
      <form v-else @submit.prevent="login">
        <template v-if="mode === 'create'">
          <p v-if="!config.registration" class="alert">管理者尚未開放註冊，請先取得配對碼或使用登入金鑰。</p>
          <label
            >帳號名稱<input
              v-model="workspace"
              required
              maxlength="32"
              placeholder="例如：我的工作空間"
              autocomplete="off"
          /></label>
          <label v-if="!config.local && config.registration"
            >{{ personal ? "一次性啟用碼" : "註冊密鑰"
            }}<input
              type="password"
              v-model="invite"
              required
              autocomplete="off"
              :placeholder="personal ? '貼上部署精靈產生的啟用碼' : '由服務管理者提供'"
          /></label>
        </template>
        <label v-else-if="mode === 'email'"
          >Cloudflare 登入 Email
          <input
            v-model.trim="email"
            type="email"
            required
            maxlength="254"
            autocomplete="email"
            placeholder="老師的電子郵件地址"
          />
        </label>
        <label v-else-if="mode === 'join'"
          >一次性配對碼
          <input
            v-model="code"
            required
            maxlength="32"
            placeholder="XXXX-XXXX-XXXX-XXXX"
            spellcheck="false"
            autocomplete="off"
          />
          <small>在第一台裝置上點選「{{ config.emailLogin ? "備用配對碼" : "新增裝置" }}」取得。</small>
        </label>
        <label v-else
          >管理者登入金鑰
          <input
            type="password"
            v-model="key"
            autocomplete="current-password"
            required
            placeholder="貼上建立帳號時取得的金鑰"
          />
          <small>一般電腦請選擇「{{ config.emailLogin ? "Email 登入" : "配對裝置" }}」。</small>
        </label>
        <label
          >這台裝置的名稱<input
            v-model="name"
            required
            maxlength="32"
            placeholder="例如：辦公室電腦"
            autocomplete="off"
        /></label>
        <fieldset>
          <legend>裝置類型</legend>
          <div class="kinds">
            <button type="button" :aria-pressed="kind === 'desktop'" @click="kind = 'desktop'">
              <Monitor />桌上型電腦
            </button>
            <button type="button" :aria-pressed="kind === 'laptop'" @click="kind = 'laptop'">
              <Laptop />筆記型電腦
            </button>
          </div>
        </fieldset>
        <p role="alert" v-if="error && !action" class="alert">{{ error }}</p>
        <button class="primary wide" :disabled="busy || (mode === 'create' && !config.registration)">
          {{
            busy
              ? "連線中…"
              : mode === "email"
                ? "寄送登入連結"
                : mode === "create"
                  ? "建立帳號並註冊本機"
                  : mode === "join"
                    ? "加入裝置清單"
                    : "登入並註冊本機"
          }}<ArrowRight />
        </button>
        <div class="note"><ShieldCheck />網頁版只同步裝置狀態，不會擷取螢幕。</div>
      </form>
    </section>
  </main>
  <main v-else class="dashboard">
    <div class="kicker"><Users />{{ session.workspace }}</div>
    <div class="heading">
      <h1>我的裝置</h1>
      <button v-if="session.owner" class="primary" :disabled="busy || !live" @click="pair">
        <Plus />{{ config.emailLogin ? "備用配對碼" : "新增裝置" }}
      </button>
    </div>
    <p role="alert" v-if="error && !action" class="alert">{{ error }}</p>
    <section class="panel directory">
      <div class="toolbar">
        <div class="filters">
          <button
            v-for="k in ['全部', '在線', '離線']"
            :key="k"
            :aria-pressed="filter === k"
            @click="filter = k"
          >
            {{ k }}
            <span>{{
              k === "全部"
                ? session.devices.length
                : live
                  ? k === "在線"
                    ? count
                    : session.devices.length - count
                  : "–"
            }}</span>
          </button>
        </div>
        <div :class="['status', { online: live }]">
          <Wifi v-if="live" /><RefreshCw v-else />{{ live ? "即時同步" : "重新連線中" }}
        </div>
      </div>
      <div class="deviceGrid" v-if="devices.length">
        <article
          v-for="d in devices"
          :key="d.id"
          :style="{ '--tint': ['#366ab1', '#077f79', '#7353ae', '#ad5b45'][parseInt(d.id[0]!, 16) % 4] }"
        >
          <div :class="['deviceIcon', { on: live && d.online }]">
            <component :is="d.kind === 'laptop' ? Laptop : Monitor" />
          </div>
          <div class="info">
            <h2>{{ d.name }} <span v-if="d.id === session.current">本機</span></h2>
            <p v-if="d.assistId">ID {{ d.assistId.match(/.{3}/g)?.join(" ") }}</p>
            <p>
              {{ d.owner ? "管理者" : "個人裝置"
              }}<template v-if="live && !d.online"> · {{ ago(d.lastSeen) }}</template>
            </p>
          </div>
          <div
            :class="[
              'status',
              {
                online: live && d.online,
                slow: live && d.online && (d.kbps ?? 1000) < 1000,
                offline: live && !d.online,
              },
            ]"
            :title="
              live && d.online && d.kbps != null
                ? d.kbps
                  ? '雲端下載約 ' + d.kbps + ' kbps'
                  : '測速逾時'
                : undefined
            "
          >
            <i />{{
              !live ? "狀態待確認" : !d.online ? "離線" : (d.kbps ?? 1000) < 1000 ? "連線較慢" : "在線"
            }}
          </div>
          <button
            class="icon"
            v-if="d.id === session.current"
            aria-label="重新命名"
            title="重新命名"
            @click="show('rename', d)"
          >
            <Pencil />
          </button>
          <button
            class="icon"
            v-else-if="session.owner"
            :aria-label="'移除 ' + d.name"
            title="移除裝置"
            @click="show('remove', d)"
          >
            <Trash2 />
          </button>
          <span v-else class="spacer" />
        </article>
      </div>
      <p v-if="!devices.length" class="empty">目前沒有符合條件的裝置。</p>
    </section>
    <p class="hint">
      <Link2 />{{
        config.emailLogin
          ? "在另一台電腦開啟此服務網址，選「Email 登入」。黃燈表示雲端測速低於 1 Mbps 或逾時。"
          : session.owner
            ? "新增另一台電腦時，請在該電腦開啟同一個網址，選擇「配對裝置」。"
            : "已配對此帳號。登出後需向管理者取得新的配對碼。"
      }}
    </p>
    <Collaboration
      v-if="personal && config.collaboration === 1 && config.instance && live"
      :instance="config.instance"
    />
  </main>
  <footer>MyLink <span>·</span> M1 裝置註冊與狀態同步</footer>

  <dialog ref="modal" aria-labelledby="dialogTitle" @cancel.prevent="action !== 'key' && closeModal()">
    <form @submit.prevent="confirmAction">
      <button
        v-if="action !== 'key'"
        class="dismiss icon"
        type="button"
        @click="closeModal"
        aria-label="關閉"
      >
        <X />
      </button>
      <template v-if="action === 'key' || action === 'pair'">
        <div class="deviceIcon on"><KeyRound v-if="action === 'key'" /><Link2 v-else /></div>
        <h2 id="dialogTitle">{{ action === "key" ? "儲存管理者登入金鑰" : "配對另一台裝置" }}</h2>
        <p v-if="action === 'key'">金鑰只顯示這一次。請存入密碼管理器，日後憑此登入。請勿分享此金鑰。</p>
        <p v-else>
          {{
            config?.local ? "用同一台電腦的無痕視窗開啟此網址" : "在另一台電腦開啟此網址"
          }}，選擇「配對裝置」並輸入下方配對碼。產生新碼後舊碼立即失效。
        </p>
        <code v-if="action === 'key' || remaining" :class="{ pair: action === 'pair' }">{{
          action === "key" ? ownerKey : grouped
        }}</code>
        <small v-if="action === 'pair'">{{
          remaining
            ? "限使用一次，剩餘 " + Math.floor(remaining / 60) + " 分 " + (remaining % 60) + " 秒"
            : "配對碼已過期"
        }}</small>
        <button
          v-if="action === 'key' || remaining"
          type="button"
          class="secondary"
          @click="copy(action === 'key' ? ownerKey : grouped)"
        >
          <Check v-if="copied" /><Copy v-else />{{
            copied ? "已複製" : action === "key" ? "複製金鑰" : "複製配對碼"
          }}
        </button>
        <button v-if="action === 'key'" type="button" class="primary" @click="closeModal">
          我已妥善保存
        </button>
        <button v-else-if="!remaining" type="button" class="primary" :disabled="busy" @click="pair">
          重新產生配對碼
        </button>
        <button v-else class="text" :disabled="busy">取消配對碼</button>
      </template>
      <template v-else-if="action === 'help'">
        <h2 id="dialogTitle">使用說明</h2>
        <p v-if="config?.emailLogin">
          在自己的另一台電腦填相同服務網址及部署時使用的 Email。開啟信中連結，核對電腦名稱後再確認登入。
        </p>
        <p v-else>
          第一台選擇「建立帳號」，保存管理者金鑰。登入後點「新增裝置」，再到第二台選擇「配對裝置」。
        </p>
        <p v-if="config?.local">
          本機測試時，請在同一台電腦用一般視窗與無痕視窗模擬兩台裝置。跨網路使用需部署到同一個 HTTPS 網址。
        </p>
        <p>裝置與瀏覽器設定檔綁定。保持網頁開啟才能持續顯示在線。關閉分頁、休眠或連線中斷後可能延遲離線。</p>
        <button type="button" class="primary" @click="closeModal">知道了</button>
      </template>
      <template v-else-if="action">
        <h2 id="dialogTitle">
          {{ action === "rename" ? "重新命名本機" : action === "logout" ? "登出這台裝置？" : "移除裝置？" }}
        </h2>
        <label v-if="action === 'rename'">裝置名稱<input v-model="editName" maxlength="32" required /></label>
        <p v-else-if="action === 'logout'">
          {{
            session?.owner
              ? "下次登入需要管理者登入金鑰，請先確認已保存。"
              : config?.emailLogin
                ? "下次可使用 Email 登入。"
                : "重新加入時需要新的配對碼。"
          }}
        </p>
        <p v-else>
          「{{ selection?.name }}」將立即登出並從清單移除。{{
            selection?.owner
              ? "持有管理者金鑰的人仍可再次登入。"
              : config?.emailLogin
                ? "再次加入需重新驗證。"
                : "再次加入時需要新的配對碼。"
          }}
        </p>
        <button :class="action === 'rename' ? 'primary' : 'danger'" :disabled="busy">
          {{ action === "rename" ? "儲存" : action === "logout" ? "確認登出" : "確認移除" }}
        </button>
      </template>
      <p role="alert" v-if="error && action" class="alert">{{ error }}</p>
    </form>
  </dialog>
</template>
