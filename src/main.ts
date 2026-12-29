import { createApp } from "vue"
import Approve from "./Approve.vue"
import App from "./App.vue"
import Collaboration from "./Collaboration.vue"
import "./style.css"

// Strip invitation material before mounting. A guest never bootstraps the account UI.
const hash = location.hash
if (hash.startsWith("#approve=")) {
  history.replaceState(null, "", location.pathname)
  createApp(Approve, { token: /^#approve=([A-Za-z0-9_-]{43})$/.exec(hash)?.[1] ?? "" }).mount("#app")
} else if (hash.startsWith("#mli1=") || hash === "#guest") {
  history.replaceState(null, "", location.pathname + "#guest")
  const parts = /^#mli1=([a-f0-9-]{36})\.([A-Za-z0-9_-]{43})$/.exec(hash)
  createApp(Collaboration, { guest: true, instance: parts?.[1] ?? "", invitation: parts?.[2] ?? "" }).mount(
    "#app",
  )
} else createApp(App).mount("#app")
window.addEventListener("hashchange", () => {
  if (/^#(approve|mli1)=/.test(location.hash)) location.reload()
})
