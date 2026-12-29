// Interactive test. Only a synthetic, silent video is generated. No network or recordings of the desktop.
import { chromium } from "@playwright/test"
import { execFileSync } from "node:child_process"

const browser = await chromium.launch({
  channel: process.env.MYLINK_BROWSER || "msedge",
  headless: false,
  args: ["--window-position=20,20", "--window-size=680,480"],
})
try {
  const page = await browser.newPage({ viewport: null, offline: true })
  await page.setContent('<body style="margin:0"><video muted loop style="width:100vw;height:100vh;object-fit:cover"></video>')
  const center = await page.evaluate(async () => {
    const video = document.querySelector("video")
    const chart = document.createElement("canvas")
    chart.width = 1280
    chart.height = 720
    const ctx = chart.getContext("2d")
    const input = chart.captureStream(24)
    const recorder = new MediaRecorder(input, { mimeType: "video/webm;codecs=vp8" })
    const data = new Promise((resolve) => (recorder.ondataavailable = (e) => resolve(e.data)))
    recorder.start()
    for (let i = 0; i < 36; i++) {
      ctx.fillStyle = ["steelblue", "goldenrod", "seagreen"][Math.floor(i / 6) % 3]
      ctx.fillRect(0, 0, chart.width, chart.height)
      ctx.fillStyle = "white"
      ctx.fillRect(i * 30, 30, 45, 45)
      await new Promise((resolve) => setTimeout(resolve, 42))
    }
    recorder.stop()
    video.src = URL.createObjectURL(await data)
    input.getTracks().forEach((track) => track.stop())
    await video.play()
    return [screenX + outerWidth / 2, screenY + outerHeight - innerHeight / 2].map((n) =>
      String(Math.round(n * devicePixelRatio)),
    )
  })
  execFileSync("dotnet", ["windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.dll", "--test-video", ...center],
    { stdio: "inherit", windowsHide: true, timeout: 15000 })
} finally {
  await browser.close()
}
