<script setup lang="ts">
import { onMounted, ref } from "vue"
import { Monitor, Laptop } from "@lucide/vue"
import { api, ApiError } from "./client"

const props = defineProps<{ token: string }>()
const host = location.host
const device = ref<{ name: string; kind: string; desktop?: boolean }>()
const busy = ref(false)
const message = ref("正在檢查這次登入…")
let instance = ""
async function act(action: "preview" | "approve" | "reject") {
  if (busy.value) return
  busy.value = true
  try {
    if (action === "preview") instance = (await api<{ instance: string }>("config")).instance
    const data = { instance, token: props.token }
    if (action === "preview") {
      device.value = await api("email/preview", data)
      message.value = "請核對下方電腦名稱。只有你本人正在新增這台電腦時，才請確認登入。"
    } else {
      await api("email/" + action, data)
      device.value = undefined
      message.value =
        action === "approve"
          ? "已確認登入。請回到剛才的電腦，稍候幾秒就能看到裝置清單。"
          : "已拒絕登入。這台電腦無法使用此連結加入。"
    }
  } catch (e) {
    if (e instanceof ApiError && e.status === 410) device.value = undefined
    message.value = e instanceof ApiError ? e.message : "無法連上服務，請重新開啟信中連結。"
  } finally {
    busy.value = false
  }
}
onMounted(() => act("preview"))
</script>

<template>
  <main class="panel approval">
    <div class="kicker">MyLink Personal</div>
    <h2>確認新電腦登入</h2>
    <small>{{ host }}</small>
    <p role="status">{{ message }}</p>
    <template v-if="device">
      <h2><Laptop v-if="device.kind === 'laptop'" /><Monitor v-else /> {{ device.name }}</h2>
      <p v-if="device.desktop"><strong>包含雙向遠端控制</strong><br />這台電腦與同一信箱驗證的 Windows 電腦可以互相查看桌面、操作鍵盤和滑鼠。連線時不會再次詢問。請勿在共用電腦上啟用。</p>
      <button class="primary wide" :disabled="busy" @click="act('approve')">確認登入</button>
      <button class="wide" :disabled="busy" @click="act('reject')">拒絕登入</button>
    </template>
  </main>
</template>
<style scoped>
.approval {
  max-width: min(460px, 94%);
  margin: 10vh auto;
  padding: 32px;
  display: grid;
  gap: 18px;
  overflow-wrap: anywhere;
}
</style>
