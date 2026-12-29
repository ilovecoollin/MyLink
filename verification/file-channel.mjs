// Local transport feasibility check. Two separate, empty browser contexts.
// No user files, credentials, cloud signalling, STUN/TURN servers or screen APIs.
import { chromium } from "playwright"
import assert from "node:assert/strict"

const channel = process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined)
const browser = await chromium.launch({ channel })
const timeout = setTimeout(() => browser.close(), 40_000)
try {
  const [a, b] = await Promise.all([browser.newPage(), browser.newPage()])
  for (const p of [a, b]) {
    // Serve an empty secure origin from the test harness without any network request.
    await p.route("**/*", (route) => route.fulfill({ contentType: "text/html", body: "<title>Test</title>" }))
    await p.goto("https://mylink.invalid/")
    await p.evaluate(() => {
      const pc = new RTCPeerConnection({ iceServers: [] })
      const dc = pc.createDataChannel("test", { ordered: true, negotiated: true, id: 0 })
      dc.binaryType = "arraybuffer"
      const parts = []
      const sum = async (data) => Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", data)))
      const received = new Promise((resolve, reject) => {
        dc.onmessage = async ({ data }) => {
          if (data instanceof ArrayBuffer) {
            parts.push(data)
            return
          }
          if (data !== "end") return reject(new Error("Unexpected frame"))
          const bytes = await new Blob(parts).arrayBuffer()
          resolve({ size: bytes.byteLength, digest: await sum(bytes) })
        }
      })
      const send = async (size) => {
        const data = new Uint8Array(size)
        const block = 16 * 1024
        dc.bufferedAmountLowThreshold = 128 * 1024
        for (let offset = 0; offset < size; offset += block) {
          if (dc.bufferedAmount > 512 * 1024) {
            await new Promise((done) => dc.addEventListener("bufferedamountlow", done, { once: true }))
          }
          const slice = data.subarray(offset, offset + block)
          crypto.getRandomValues(slice)
          dc.send(slice)
        }
        dc.send("end")
        return { size, digest: await sum(data) }
      }
      async function describe(offer) {
        if (offer) await pc.setRemoteDescription(offer)
        const gathered = new Promise((done) => {
          pc.onicegatheringstatechange = () => {
            if (pc.iceGatheringState === "complete") done()
          }
        })
        await pc.setLocalDescription()
        if (pc.iceGatheringState !== "complete") await gathered
        return pc.localDescription.toJSON()
      }
      window.check = { pc, dc, describe, send, received }
    })
  }
  // The local test runner passes only session descriptions between A and B.
  const offer = await a.evaluate(() => window.check.describe())
  const answer = await b.evaluate((value) => window.check.describe(value), offer)
  await a.evaluate((value) => window.check.pc.setRemoteDescription(value), answer)
  for (const p of [a, b]) {
    await p.waitForFunction(() => window.check.dc.readyState === "open", null, { timeout: 15_000 })
  }
  for (const [from, to, n, direction] of [
    [a, b, 5 * 1024 * 1024, "A to B"],
    [b, a, 1024 * 1024 + 7, "B to A"],
  ]) {
    const sent = await from.evaluate((n) => window.check.send(n), n)
    const got = await to.evaluate(() => window.check.received)
    assert.deepEqual(got, sent)
    console.log(direction, got.size, "bytes, SHA-256 match")
  }
  for (const p of [a, b]) {
    const result = await p.evaluate(async () => {
      const { pc } = window.check
      const stats = await pc.getStats()
      const transport = [...stats.values()].find((s) => s.type === "transport" && s.selectedCandidatePairId)
      const pair = stats.get(transport.selectedCandidatePairId)
      const kinds = [pair.localCandidateId, pair.remoteCandidateId].map((id) => stats.get(id).candidateType)
      return { kinds, media: pc.getTransceivers().length }
    })
    assert.deepEqual(result, { kinds: ["host", "host"], media: 0 })
  }
  console.log("Verified direct host-to-host data channel with zero media transceivers.")
} finally {
  clearTimeout(timeout)
  await browser.close()
}
