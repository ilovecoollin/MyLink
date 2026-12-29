import { defineConfig } from "@playwright/test"
import { createHash, randomUUID } from "node:crypto"
const url = "http://127.0.0.1:8794"
const hash = createHash("sha256").update("test-only-local-activation").digest("hex")
export default defineConfig({
  testDir: "./setup/tests",
  testMatch: "personal.spec.ts",
  workers: 1,
  timeout: 30000,
  outputDir: "test-results/personal",
  use: {
    baseURL: url,
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
    trace: "off",
  },
  webServer: {
    command: `node scripts/wrangler.mjs dev --local --assets .wrangler/personal-app --ip 127.0.0.1 --port 8794 --inspector-port 9244 --show-interactive-dev-session=false --persist-to .wrangler/p-${randomUUID().slice(0, 12)} --var PERSONAL_INSTANCE:local-personal --var ACTIVATION_HASH:${hash}`,
    url: url + "/api/config",
    timeout: 60000,
    reuseExistingServer: false,
  },
})
