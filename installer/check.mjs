import { execFileSync } from "node:child_process"
import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  realpathSync,
  rmSync,
  writeFileSync,
} from "node:fs"
import { dirname, join, resolve } from "node:path"
import { tmpdir } from "node:os"
import { fileURLToPath } from "node:url"
import { setTimeout as delay } from "node:timers/promises"
import assert from "node:assert/strict"

process.chdir(fileURLToPath(new URL("../", import.meta.url)))
const { version } = JSON.parse(readFileSync("package.json", "utf8"))
const installer = resolve("artifacts", "MyLink-Setup-" + version + "-win-x64.exe")
const temp = realpathSync(tmpdir())
const root = mkdtempSync(join(temp, "MyLink-test-"))
const folder = join(root, "MyLink Personal")
const client = join(folder, "MyLink.exe")
const shortcut = join(root, "Desktop", "MyLink Personal.lnk")
const deploy = join(folder, "Deploy")
const test = resolve("windows/MyLink.Tests/bin/Release/net10.0-windows10.0.19041.0/MyLink.Tests.exe")
const env = { ...process.env, TEMP: root, TMP: root, LOCALAPPDATA: root, APPDATA: root }
for (const key of Object.keys(env))
  if (/^(path$|node_|npm_|cf_|cloudflare_|wrangler_)/i.test(key)) delete env[key]
env.PATH = join(env.SystemRoot, "System32") + ";" + env.SystemRoot
const run = (exe, args) =>
  execFileSync(exe, args, {
    env,
    windowsHide: true,
    stdio: "inherit",
    timeout: 180_000,
  })
const install = (...args) => {
  run(installer, ["/S", "/TEST", ...args])
  assert.ok(existsSync(client), "Missing installed app in isolated TEMP")
  assert.deepEqual(readFileSync(join(folder, "Audio-LICENSE.txt")), readFileSync("windows/Audio-LICENSE.txt"))
  run(client, ["--check-package"])
  assert.ok(existsSync(shortcut), "Missing desktop shortcut")
  run(join(env.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"), [
    "-NoProfile",
    "-NonInteractive",
    "-Command",
    `$ErrorActionPreference = "Stop"
     $link = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $env:TEMP "Desktop\\MyLink Personal.lnk"))
     $exe = Join-Path $env:TEMP "MyLink Personal\\MyLink.exe"
     if ($link.TargetPath -ne $exe -or $link.Arguments -or $link.IconLocation.Split(',')[0] -ne $exe) {
       throw "Invalid MyLink shortcut"
     }`,
  ])
}
const uninstall = async () => {
  run(join(folder, "Uninstall-MyLink.exe"), ["/S"])
  for (let i = 0; i < 150 && existsSync(join(folder, "Uninstall-MyLink.exe")); i++) await delay(100)
  assert.ok(!existsSync(client))
  assert.ok(!existsSync(join(folder, "Audio-LICENSE.txt")))
  assert.ok(!existsSync(join(deploy, "node.exe")))
}

console.log("Testing installer in", root)
const profile = join(root, "MyLink", "Client", "personal.dat")
mkdirSync(dirname(profile), { recursive: true })
writeFileSync(profile, "preserve")
install("/CLIENTONLY")
assert.ok(!existsSync(deploy))
console.log("PASS client-only install without Node.js")
rmSync(shortcut)
install()
console.log("PASS desktop shortcut target, icon and repair on upgrade")
for (const path of [
  "node.exe",
  "node_modules/@napi-rs/keyring-win32-x64-msvc/package.json",
  ".wrangler/setup-ui/index.html",
  ".wrangler/personal-app/index.html",
])
  assert.ok(existsSync(join(deploy, path)), "Missing " + path)
for (const path of [
  ".env",
  ".dev.vars",
  ".wrangler/state",
  ".git",
  "node_modules/vite",
  "node_modules/playwright",
])
  assert.ok(!existsSync(join(deploy, path)), "Unexpected " + path)
run(test, ["--installed", folder])
await uninstall()
assert.ok(!existsSync(shortcut), "Desktop shortcut was left behind")
for (let i = 0; i < 30 && existsSync(folder); i++) await delay(100)
assert.ok(!existsSync(folder), "Unexpected files left after removing the full install")
assert.equal(readFileSync(profile, "utf8"), "preserve")
console.log("PASS full uninstall, clean installation directory and preserved profile")
install()
install("/CLIENTONLY")
assert.ok(!existsSync(deploy), "Changing to client-only left deployment tools behind")
const keep = join(folder, "unrelated.txt")
writeFileSync(keep, "test")
writeFileSync(shortcut, "replaced shortcut")
await uninstall()
assert.equal(readFileSync(shortcut, "utf8"), "replaced shortcut")
assert.equal(readFileSync(keep, "utf8"), "test")
console.log("PASS reinstall, remove optional tools, preserve unrelated files at uninstall")
if (dirname(root) === temp && realpathSync(root) === root)
  rmSync(root, { recursive: true, maxRetries: 6, retryDelay: 250 })
