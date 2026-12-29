import { makeCloud } from "./cloudflare.mjs"
import { startSetup } from "./service.mjs"

// The parent owns our stdin pipe. Only the one-time loopback URL and a verified
// public service address cross stdout. Never forward a plan, token or error.
const send = (value) => process.stdout.write(JSON.stringify(value) + "\n")
const { url, stop } = await startSetup({
  cloud: makeCloud({ prebuilt: true }),
  onVerified: (address) => send({ address }),
})
process.stdout.on("error", stop)
process.stdin.once("end", stop)
process.stdin.resume()
process.stdin.unref()
send({ url })
