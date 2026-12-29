import { spawn } from "node:child_process"
import { startSetup } from "./service.mjs"

const { url, stop } = await startSetup()
console.log("\nMyLink Personal · 本機部署精靈\n")
console.log("若瀏覽器未自動開啟，請在這台電腦開啟下方網址。請勿分享網址。\n")
console.log(url)
console.log("\n保留這個視窗直到操作完成。閒置 30 分鐘後精靈將自動關閉。")
process.once("SIGINT", stop)
if (!process.argv.includes("--no-open") && process.env.MYLINK_NO_OPEN !== "1") {
  const [app, ...args] =
    process.platform === "win32"
      ? ["rundll32.exe", "url.dll,FileProtocolHandler"]
      : [process.platform === "darwin" ? "open" : "xdg-open"]
  const browser = spawn(app, [...args, url], { windowsHide: true, stdio: "ignore" })
  browser.on("error", () => console.log("請複製上方網址到瀏覽器。"))
  browser.unref()
}
