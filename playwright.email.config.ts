import { defineConfig } from "@playwright/test"
import { createHash, randomUUID } from "node:crypto"
const url = "http://127.0.0.1:8812"
const hash = (value: string) => createHash("sha256").update(value).digest("hex")
const id = "77d21bd4-ddab-466d-b460-1f892ad8b411"
export default defineConfig({
  testDir: "./verification",
  testMatch: "email.spec.ts",
  workers: 1,
  timeout: 45000,
  outputDir: "test-results/email",
  use: {
    baseURL: url,
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
    trace: "off",
  },
  webServer: [{
    command: "node scripts/wrangler.mjs dev --config wrangler.assist.jsonc --local --ip 127.0.0.1 --port 8813 --inspector-port 9263 --show-interactive-dev-session=false --persist-to .wrangler/home-" + randomUUID(),
    port: 8813,
    reuseExistingServer: false,
  }, {
    command:
      "node scripts/wrangler.mjs dev verification/mail-worker.ts --local --ip 127.0.0.1 --port 8812 --inspector-port 9262 --show-interactive-dev-session=false --persist-to .wrangler/email-" +
      randomUUID() +
      " --var PERSONAL_INSTANCE:" +
      id +
      " --var ACTIVATION_HASH:" +
      hash("local-test") +
      " --var LOGIN_HOST:mylink.fixture.workers.dev --var LOGIN_EMAIL_HASH:" +
      hash(id + ":teacher@example.com"),
    url: url + "/api/config",
    timeout: 60000,
    reuseExistingServer: false,
  }],
})
