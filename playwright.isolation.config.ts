import { defineConfig } from "@playwright/test"

// Two local Wrangler processes emulate independently owned deployments.
// Keep both away from the user's local preview and the ordinary M1 test data.
export default defineConfig({
  testDir: "./verification",
  testMatch: "isolation.spec.ts",
  outputDir: "test-results/isolation",
  workers: 1,
  use: { trace: "off" },
  webServer: [8795, 8796].map((port) => ({
    command: [
      "node scripts/wrangler.mjs dev --local --ip 127.0.0.1 --show-interactive-dev-session=false",
      `--port ${port} --inspector-port ${port + 450} --persist-to .wrangler/isolation-${port}`,
      `--var REGISTRATION_KEY:local-test-only-registration-${port}`,
    ].join(" "),
    url: `http://127.0.0.1:${port}/api/config`,
    timeout: 60_000,
    reuseExistingServer: false,
  })),
})
