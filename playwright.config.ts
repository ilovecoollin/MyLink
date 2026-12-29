import { defineConfig } from "@playwright/test"

const baseURL = "http://127.0.0.1:8791"
export default defineConfig({
  testDir: "./tests",
  workers: 1,
  timeout: 35_000,
  use: {
    baseURL,
    browserName: "chromium",
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
    trace: "off",
  },
  webServer: {
    command:
      "node scripts/wrangler.mjs dev --local --ip 127.0.0.1 --port 8791 --inspector-port 9241 --persist-to .wrangler/test-state --show-interactive-dev-session=false --var REGISTRATION_KEY:test-only-invite-not-for-production",
    url: baseURL + "/api/config",
    timeout: 60_000,
    reuseExistingServer: false,
  },
})
