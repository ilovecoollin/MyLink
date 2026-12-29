import { defineConfig } from "@playwright/test"
import { createHash, randomUUID } from "node:crypto"
const hash = createHash("sha256").update("collaboration-test-activation").digest("hex")
export default defineConfig({
  testDir: "./verification",
  testMatch: "collaboration.spec.ts",
  workers: 1,
  timeout: 55000,
  expect: { timeout: 9000 },
  outputDir: "test-results/collaboration",
  use: {
    trace: "off",
    channel: process.env.MYLINK_BROWSER || (process.platform === "win32" ? "msedge" : undefined),
  },
  webServer: [8799, 8800].map((port) => ({
    command: [
      "node scripts/wrangler.mjs dev --local --ip 127.0.0.1 --show-interactive-dev-session=false",
      `--port ${port} --inspector-port ${port + 450} --persist-to .wrangler/c-${randomUUID().slice(0, 12)}`,
      `--var PERSONAL_INSTANCE:${randomUUID()} --var ACTIVATION_HASH:${hash}`,
    ].join(" "),
    url: `http://127.0.0.1:${port}/api/config`,
    timeout: 60_000,
    reuseExistingServer: false,
  })),
})
