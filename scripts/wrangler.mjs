// The Windows keyring binding lives in this project's node_modules.
// Limit the npm prefix change to Wrangler and its children.
import { spawn } from "node:child_process"
import { fileURLToPath } from "node:url"
const root = fileURLToPath(new URL("../", import.meta.url))
const child = spawn(process.execPath, ["node_modules/wrangler/bin/wrangler.js", ...process.argv.slice(2)], {
  cwd: root,
  stdio: "inherit",
  env: { ...process.env, npm_config_prefix: root, WRANGLER_SEND_METRICS: "false" },
})
child.on("exit", (code) => (process.exitCode = code ?? 1))
