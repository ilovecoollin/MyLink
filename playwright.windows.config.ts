import { defineConfig } from "@playwright/test"
import { createHash, randomUUID } from "node:crypto"

const hash = createHash("sha256")
  .update("mlp_" + "x".repeat(43))
  .digest("hex")
export default defineConfig({
  testDir: "./verification",
  testMatch: "windows.spec.ts",
  outputDir: "test-results/windows",
  workers: 1,
  timeout: 90_000,
  use: { trace: "off", channel: process.env.MYLINK_BROWSER || "msedge" },
  webServer: [8797, 8798].map((port) => ({
    command: [
      "node scripts/wrangler.mjs dev --local --ip 127.0.0.1 --show-interactive-dev-session=false",
      `--port ${port} --inspector-port ${port + 450} --persist-to .wrangler/w-${randomUUID().slice(0, 12)}`,
      `--var PERSONAL_INSTANCE:${randomUUID()} --var ACTIVATION_HASH:${hash}`,
    ].join(" "),
    url: `http://127.0.0.1:${port}/api/config`,
    timeout: 60_000,
    reuseExistingServer: false,
  })),
})
