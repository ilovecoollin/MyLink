<script setup lang="ts">
import { ref, computed, onMounted, onBeforeUnmount } from "vue"
import { Handshake, Copy, ArrowRight, ShieldCheck, X } from "@lucide/vue"
import type { Collaboration, Purpose } from "../shared/collaboration"

const props = defineProps<{ instance: string; guest?: boolean; invitation?: string }>()
const title = { file: "只傳檔案", assist: "請求協助" }
const purpose = ref<Purpose>("file")
const name = ref("")
const active = ref<Collaboration>()
const expanded = ref(Boolean(props.guest))
const busy = ref(false),
  copied = ref(false)
const notice = ref("")
const now = ref(Date.now())
const link = ref("")
const time = computed(() => {
  const left = Math.max(0, Math.ceil(((active.value?.expires ?? 0) - now.value) / 1000))
  return Math.floor(left / 60) + ":" + String(left % 60).padStart(2, "0")
})
const confirmed = computed(() => (props.guest ? active.value?.guestConfirmed : active.value?.hostConfirmed))
let ticket = "",
  closed = false,
  pending = false,
  epoch = 0
let clock: number, refresh: number

async function request(action: string, data: object, keepalive = false) {
  const res = await fetch("/api/collab/" + (props.guest ? "guest/" : "") + action, {
    method: "POST",
    credentials: props.guest ? "omit" : "same-origin",
    headers: { "Content-Type": "application/json" },
    redirect: "error",
    cache: "no-store",
    referrerPolicy: "no-referrer",
    body: JSON.stringify({ instance: props.instance, ...data }),
    keepalive,
    signal: AbortSignal.timeout(9000),
  })
  const value = await res.json()
  if (!res.ok) throw new Error(value.error || "協作服務無法使用。")
  return value as Collaboration
}

function clear(message: string) {
  epoch++
  active.value = undefined
  ticket = link.value = name.value = ""
  copied.value = pending = busy.value = false
  notice.value = message
}
function credentials() {
  return props.guest ? { ticket } : { id: active.value?.id }
}
async function act(action: string) {
  const poll = action === "status"
  if (busy.value || (poll && pending) || closed) return
  if (!poll) {
    busy.value = true
    notice.value = ""
    epoch++
  }
  pending = true
  const current = epoch
  const body =
    action === "create"
      ? { name: name.value, purpose: purpose.value }
      : ["preview", "decline", "accept"].includes(action)
        ? {
            invite: props.invitation,
            ...(action === "accept" && { name: name.value, purpose: active.value?.purpose }),
          }
        : {
            ...credentials(),
            ...(action === "confirm" && { code: active.value?.code, purpose: active.value?.purpose }),
          }
  try {
    const result = await request(action, body)
    if (closed || current !== epoch) return
    if (action === "stop" || action === "decline")
      return clear(action === "stop" ? "本次協作已結束。" : "已拒絕邀請。")
    if (result.invite) link.value = location.origin + "/#mli1=" + props.instance + "." + result.invite
    if (result.ticket) ticket = result.ticket
    if (result.phase !== "open") link.value = ""
    active.value = result
  } catch (e) {
    if (current !== epoch || closed) return
    const error =
      e instanceof TypeError || !(e instanceof Error) ? "連線中斷，已停止協作。請重新邀請。" : e.message
    if (action === "create" || action === "accept") notice.value = error
    else clear(error)
  } finally {
    if (current === epoch) {
      busy.value = false
      pending = false
    }
  }
}
async function copyLink() {
  try {
    await navigator.clipboard.writeText(link.value)
    copied.value = true
  } catch {
    notice.value = "請選取並複製上方完整邀請。"
  }
}
function leave() {
  if (active.value && (!props.guest || ticket)) void request("stop", credentials(), true).catch(() => {})
  clear("本次協作已結束。")
}
onMounted(() => {
  if (props.guest) {
    if (props.invitation) void act("preview")
    else notice.value = "無效的邀請，請重新取得完整連結。"
  }
  clock = window.setInterval(() => {
    now.value = Date.now()
    if (active.value && active.value.expires <= now.value) clear("邀請已過期。")
  }, 1000)
  refresh = window.setInterval(() => {
    if (active.value && (!props.guest || ticket)) void act("status")
  }, 4000)
  window.addEventListener("pagehide", leave)
})
onBeforeUnmount(() => {
  closed = true
  clearInterval(clock)
  clearInterval(refresh)
  window.removeEventListener("pagehide", leave)
  leave()
})
const domain = location.host
</script>
<template>
  <section class="panel cooperation" :class="{ guest }">
    <div v-if="guest" class="brand"><img src="/mark.svg" alt="" width="34" height="34" />MyLink</div>
    <div class="row">
      <div>
        <h2><Handshake /> {{ guest ? "同事協作邀請" : "同事協作" }}</h2>
        <p v-if="!expanded">使用五分鐘邀請與一位同事核對身分，彼此的私人裝置清單保持分開。</p>
      </div>
      <button v-if="!expanded" class="secondary" @click="expanded = true">建立協作邀請 <ArrowRight /></button>
      <button v-else-if="!guest && !active" class="text" :disabled="busy" @click="expanded = false">
        <X />收合
      </button>
      <strong v-if="active" class="clock">剩餘 {{ time }}</strong>
    </div>
    <template v-if="expanded">
      <p v-if="guest" class="domain">邀請服務 · {{ domain }}</p>
      <div v-if="!guest && !active" class="kinds">
        <button
          v-for="(caption, id) in title"
          :key="id"
          :aria-pressed="purpose === id"
          @click="purpose = id"
          :disabled="busy"
        >
          {{ caption }}
        </button>
      </div>
      <div v-if="active" class="details">
        <strong>{{ title[active.purpose] }}</strong>
        <p>邀請方 · {{ active.sender }}</p>
        <p v-if="active.guest">受邀方 · {{ active.guest }}</p>
        <p>{{ active.purpose === "file" ? "邀請方預計傳檔給受邀方。" : "邀請方希望受邀方提供協助。" }}</p>
      </div>
      <p class="limit"><ShieldCheck /> M1.3 只核對雙方意願，沒有傳檔、畫面或鍵鼠權限。</p>
      <form
        v-if="guest ? active?.phase === 'open' : !active"
        @submit.prevent="act(guest ? 'accept' : 'create')"
      >
        <label
          >本次稱呼與裝置別名<input
            v-model.trim="name"
            required
            maxlength="32"
            placeholder="例如 林老師・教室筆電"
            autocomplete="off"
            :disabled="busy"
        /></label>
        <div class="actions">
          <button type="submit" class="primary" :disabled="!name || busy">
            {{ guest ? "接受並核對" : "產生一次性邀請" }}
          </button>
          <button v-if="guest" type="button" class="text" @click="act('decline')" :disabled="busy">
            拒絕邀請
          </button>
        </div>
      </form>
      <template v-if="link">
        <p>請私下傳給一位同事。對方可在 Windows 版貼上邀請，或用瀏覽器開啟。</p>
        <code class="share">{{ link }}</code>
        <button class="secondary" @click="copyLink"><Copy />{{ copied ? "已複製" : "複製邀請" }}</button>
      </template>
      <template v-if="active?.phase === 'checking'">
        <p>透過校內電話或當面核對雙方別名、用途及下方六位數字。資料不符請立即結束。</p>
        <strong class="verification">{{ active.code }}</strong>
        <button v-if="!confirmed" class="primary" :disabled="busy" @click="act('confirm')">
          核對相符，我同意
        </button>
        <p v-else>已確認，等候對方核對。</p>
      </template>
      <strong v-if="active?.phase === 'ready'" class="ready">雙方已確認，本次協作成立</strong>
      <button
        v-if="active && !(guest && active.phase === 'open')"
        class="text end"
        @click="act('stop')"
        :disabled="busy"
      >
        {{ active.phase === "open" ? "撤銷邀請" : "結束協作" }}
      </button>
      <p v-if="notice" role="status" class="notice">{{ notice }}</p>
      <p v-if="guest && !active && busy">正在檢查邀請…</p>
    </template>
  </section>
</template>
<style scoped>
.cooperation {
  padding: 26px;
  margin: 24px 0;
  display: grid;
  gap: 16px;
  grid-template-columns: minmax(0, 1fr);
}
.cooperation.guest {
  width: min(92%, 580px);
  margin: 6vh auto;
}
.row,
.actions,
.limit,
h2 {
  display: flex;
  align-items: center;
  gap: 12px;
}
.row,
.actions {
  flex-wrap: wrap;
  justify-content: space-between;
}
h2 svg,
.limit svg {
  color: var(--blue);
  flex: none;
  width: 22px;
}
.row p {
  margin-top: 6px;
}
.limit,
.ready {
  color: var(--green);
  font-size: 14px;
}
.clock,
.details strong {
  font-weight: 700;
}
.details,
.notice {
  padding: 14px 18px;
  border-radius: 12px;
  background: #f0f5ff;
  overflow-wrap: anywhere;
}
.domain,
.details p {
  font-size: 14px;
}
.verification {
  font:
    700 32px Consolas,
    monospace;
  letter-spacing: 0.2em;
  text-align: center;
}
.share {
  user-select: all;
  word-break: break-all;
  font-size: 14px;
  white-space: normal;
}
.end {
  color: #ae3644;
  justify-self: center;
}
form {
  display: grid;
  gap: 14px;
}
@media (max-width: 480px) {
  .cooperation {
    padding: 18px;
  }
  .actions {
    gap: 6px;
  }
  .limit {
    align-items: flex-start;
  }
}
</style>
