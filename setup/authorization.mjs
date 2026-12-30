import { randomUUID } from "node:crypto"
import { SetupError } from "./cloudflare.mjs"

// Closing an external browser tab does not notify Wrangler. Give each login
// its own lifetime, independent of page reloads and delayed callbacks.
export function authorize(cloud, timeout, complete) {
  const controller = new AbortController()
  const timer = setTimeout(() => finish([], "登入等待已逾時，請重新登入 Cloudflare。"), timeout)
  let done = false
  function finish(accounts, message) {
    if (done) return
    done = true
    clearTimeout(timer)
    if (message) controller.abort()
    complete(accounts, message)
  }
  // Register the attempt before even a synchronous failure can complete it.
  Promise.resolve()
    .then(() => {
      controller.signal.throwIfAborted()
      return cloud.login(controller.signal)
    })
    .then(
      (list) => finish(list, list.length ? undefined : "未完成 Cloudflare 登入，請重新登入。"),
      (e) => finish([], e instanceof SetupError ? e.message : "登入未完成，請重新登入。"),
    )
  return {
    id: randomUUID(),
    cancel: () => finish([], "已取消登入。需要時可重新登入 Cloudflare。"),
  }
}
