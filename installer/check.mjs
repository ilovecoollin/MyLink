import { createHash, randomUUID } from "node:crypto"
import { execFileSync } from "node:child_process"
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  realpathSync,
  rmSync,
  writeFileSync,
} from "node:fs"
import { basename, dirname, join, resolve } from "node:path"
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
const startupLink = join(root, "Startup", "MyLink Personal.lnk")
const startInTray = join(root, "MyLink", "Client", "start-in-tray")
const deploy = join(folder, "Deploy")
const backups = join(root, "MyLink", "WizardBackups")
const leftovers = () => (existsSync(backups) ? readdirSync(backups) : [])
const bundle = join(folder, "Deploy.zip")
const checksum = join(folder, "Deploy.sha256")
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
function simulateOptIn(args = "--startup") {
  mkdirSync(dirname(startupLink), { recursive: true })
  run(join(env.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"), [
    "-NoProfile", "-NonInteractive", "-Command",
    `$ErrorActionPreference = "Stop"
     $link = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $env:TEMP "Startup\\MyLink Personal.lnk"))
     $link.TargetPath = Join-Path $env:TEMP "MyLink Personal\\MyLink.exe"
     $link.Arguments = "${args}"
     $link.Save()`,
  ])
  writeFileSync(startInTray, "")
}
const install = (...args) => {
  run(installer, ["/S", "/TEST", ...args])
  assert.ok(existsSync(client), "Missing installed app in isolated TEMP")
  assert.deepEqual(readFileSync(join(folder, "Audio-LICENSE.txt")), readFileSync("windows/Audio-LICENSE.txt"))
  assert.ok(readFileSync(join(folder, "dotnet-ThirdPartyNotices.txt"), "utf8").includes("BouncyCastle.Cryptography"))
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
  // NSIS returns before its temporary process finishes removing the wizard tree.
  const uninstaller = join(folder, "Uninstall-MyLink.exe")
  for (let i = 0; i < 600 && existsSync(uninstaller); i++) await delay(100)
  assert.ok(!existsSync(uninstaller), "Uninstaller still present after 60 seconds")
  assert.ok(!existsSync(client))
  assert.ok(!existsSync(join(folder, "Audio-LICENSE.txt")))
  assert.ok(!existsSync(join(deploy, "node.exe")))
  assert.ok(!existsSync(bundle) && !existsSync(checksum), "Wizard bundle left behind")
}

const digest = (file) => createHash("sha256").update(readFileSync(file)).digest("hex")
const expected = digest(resolve("artifacts", "MyLink-win-x64", "MyLink.exe"))
const restart = join(root, "restart.txt")
const staged = join(root, "MyLink", "Updates", randomUUID().replaceAll("-", ""), basename(installer))
mkdirSync(dirname(staged), { recursive: true })
copyFileSync(installer, staged)
function upgrade(legacy, hasWizard, priorRelease = false) {
  const migrate = hasWizard && !existsSync(join(deploy, "setup", "authorization.mjs"))
  const before = leftovers()
  const script = join(deploy, "setup", "installed.mjs")
  const uninstaller = join(folder, "Uninstall-MyLink.exe")
  const original = hasWizard ? digest(uninstaller) : null
  // A current wizard is kept in place. Older runtimes are backed up intact.
  const marker = "// installed wizard must survive an in-app update\n"
  if (hasWizard) writeFileSync(script, marker, { flag: "a" })
  rmSync(restart, { force: true })
  // Deliberately omit /S. The package must decide to skip its pages by itself.
  run(legacy ? staged : installer, legacy ? ["/TEST"] : ["/TEST", "/UPDATE"])
  assert.equal(readFileSync(restart, "utf8"), "0", "Automatic client restart did not pass the package check")
  assert.equal(digest(client), expected, "Wrong client installed")
  assert.equal(existsSync(deploy), hasWizard, "Changed optional tools on update")
  if (hasWizard) {
    assert.ok(existsSync(join(deploy, "node.exe")))
    assert.ok(existsSync(join(deploy, "setup", "authorization.mjs")))
    if (migrate) {
      const added = leftovers().filter((name) => !before.includes(name))
      assert.equal(added.length, 1)
      assert.ok(readFileSync(join(backups, added[0], "setup", "installed.mjs"), "utf8").endsWith(marker))
      assert.equal(digest(join(deploy, "setup", "service.mjs")), digest("setup/service.mjs"))
      assert.equal(digest(join(deploy, "setup", "cloudflare.mjs")), digest("setup/cloudflare.mjs"))
      assert.notEqual(digest(uninstaller), original)
    } else {
      assert.ok(readFileSync(script, "utf8").endsWith(marker))
      if (priorRelease) assert.notEqual(digest(uninstaller), original, "Missing startup-aware uninstaller")
      else assert.equal(digest(uninstaller), original, "Lost current wizard removal manifest")
    }
  }
  assert.equal(readFileSync(profile, "utf8"), "preserve")
  console.log("PASS unattended update and restart, legacy path=%s, wizard=%s", legacy, hasWizard)
}

console.log("Testing installer in", root)
const profile = join(root, "MyLink", "Client", "personal.dat")
mkdirSync(dirname(profile), { recursive: true })
writeFileSync(profile, "preserve")
assert.doesNotMatch(readFileSync("installer/MyLink.nsi", "utf8"), /!insertmacro\s+MUI_PAGE_COMPONENTS/i)
install()
assert.ok(!existsSync(deploy), "Installing the client should not extract the wizard")
assert.equal(readFileSync(checksum, "utf8"), digest(bundle))
assert.ok(!existsSync(startupLink) && !existsSync(startInTray), "Unexpected startup defaults")
simulateOptIn()
const startupHash = digest(startupLink)
console.log("PASS fresh install without a components page, wizard is compressed, startup off")
const originalHash = readFileSync(checksum)
writeFileSync(checksum, "0".repeat(64))
assert.throws(() => run(client, ["--prepare-wizard"]), (error) => error.status === 1)
assert.ok(!existsSync(deploy), "Invalid wizard was extracted")
writeFileSync(checksum, originalHash)
console.log("PASS damaged wizard package rejected before extraction")
upgrade(false, false)
upgrade(true, false)
rmSync(shortcut)
install()
assert.ok(!existsSync(deploy))
run(test, ["--installed", folder])
console.log("PASS on-demand extraction and desktop shortcut repair")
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
upgrade(true, true)
upgrade(false, true)
const retained = digest(join(deploy, "setup", "installed.mjs"))
install()
assert.equal(digest(join(deploy, "setup", "installed.mjs")), retained, "Default reinstall replaced existing wizard")
assert.ok(existsSync(startInTray) && digest(startupLink) === startupHash)
console.log("PASS default reinstall preserves existing wizard, startup shortcut and tray preference")
run(test, ["--installed", folder])
await uninstall()
assert.ok(!existsSync(startupLink) && !existsSync(startInTray), "Login settings remain after removal")
assert.ok(!existsSync(shortcut), "Desktop shortcut was left behind")
for (let i = 0; i < 30 && existsSync(folder); i++) await delay(100)
assert.ok(!existsSync(folder), "Unexpected files left after removing the full install")
assert.equal(readFileSync(profile, "utf8"), "preserve")
console.log("PASS full uninstall, clean installation directory and preserved profile")
// Exercise both the existing wizard and client-only upgrade paths.
for (const [previous, sha256, legacy, hasWizard] of [
  ["0.2.21", "6e0751c985daa2ca8a094d96bb7c821d34e61f04cf04347815156f801ef84c47", true, true],
  ["0.2.22", "6d7bb02d267b81a90b33efd34ce96c3ee490072aec19533968ce121d15b6b557", false, true],
  ["0.2.23", "62a074dddd0f214ce27b5e0d844ee6eb6d41d0e8cdaecd4c527c239bb713cb22", false, false],
  ["0.2.25", "87369c97b7029796c7f8d3e3b646aa072bb22629e465fc3080e660235b4e00ef", false, true],
  ["0.2.26", "53999df86571c99e1b28032118cd5ed2a15146a68060a67a6099df47c9195f5f", false, true],
  ["0.2.27", "483830125e69379352c87728c85bf1769f9ac6c6edf7856a7cf2421cc1eae039", false, true],
  ["0.2.28", "e0ca7cfd0fe497450336cb996c9ee989cede7145e74e6f03f1c073667cd53cf3", false, true],
  ["0.2.29", "d0a3110f02744ab9d16201b3fde9d6b22a47800fadf37a8ed4d3fe89d07a2258", false, true],
  ["0.2.30", "0ea4a883406ad85086ade7720fb3ee372d112520c6ce31c048f48ffb39d4f272", false, true],
  ["0.2.31", "c1535bdc5d0d739780dd48915d1eaf80d4ecc031376aa3c9e3ecb1e56f512498", false, true],
  ["0.2.32", "5dd5eea45a2ccf3015524abc4821af957a151df4dd55d784bce277b1a893aae2", false, true],
  ["0.2.33", "fb4083dd445ae5b0b880d30a42fb757f007b9b81383e0f3e1f8150d82ad32493", false, true],
  ["0.2.34", "1c521f190f350f9cdc8c9adfc2b151d4f9d7eee5e68ce96028361e9175ea8b21", false, true],
  ["0.2.35", "0f77c47c7ab75e8de77cf765a6ee6b782ad80c4a398c34010d7e10a2f84045d6", false, true],
  ["0.2.36", "1eed8a7b3fd99e3370712469ddacab6d9d4af4ec725d07e592e0f9cfa0787695", false, true],
  ["0.2.37", "a15a62dd94541279b75a7e362be0c2af864c03cea131120e1e4eb111aa49c2a1", false, true],
  ["0.2.38", "306194a2038f9d3002db01f618b1fa491732899a7fb3bc68a9321c2337612127", false, true],
  ["0.2.39", "c95143047f46be425b2177e00d190b827dee18dfb915ac073b5ffeb474276706", false, true],
  ["0.2.40", "fd652f2302a14619fb9d4092ed6fb3c1c933a0e62fe6fc7bb62d3e0e82b80697", false, true],
  ["0.2.41", "e1363cab7b771262e41d535dfc6c147efeff95406f398d4db67041ad55b7252e", false, true],
  ["0.2.42", "4166d97304eb9e4bf7291992b6f97482c557920658e17b02a0d565494958b150", false, true],
  ["0.2.43", "a456d6a9afd36dc3cb5fb57978ef8ec033f5779b86731b82dc805716c5adec69", false, true],
  ["0.2.44", "4e69feb29bc7dd36eb62d5372ad6d51324f2ab2fbf3e4e2a7dc3a088be88ee25", false, true],
  ["0.2.45", "b3d8f52d6c0e0573a5c4745fbf031f8932bebb119cc17809304b2736315cc689", false, true],
  ["0.2.46", "e72152110deadcb26ddb3261d9965aedf271cd9a069da74cbf0a47ea5ed37439", false, true],
]) {
  const prior = resolve("artifacts", "MyLink-Setup-" + previous + "-win-x64.exe")
  if (!existsSync(prior)) continue
  assert.equal(digest(prior), sha256)
  run(prior, ["/S", "/TEST", ...(["0.2.25","0.2.26","0.2.27","0.2.28","0.2.29","0.2.30","0.2.31","0.2.32","0.2.33","0.2.34","0.2.35","0.2.36","0.2.37","0.2.38","0.2.39","0.2.40","0.2.41","0.2.42","0.2.43","0.2.44","0.2.45","0.2.46"].includes(previous) ? ["/WITHWIZARD"] : [])])
  assert.notEqual(digest(client), expected)
  upgrade(legacy, hasWizard, true)
  assert.ok(!existsSync(startupLink) && !existsSync(startInTray))
  if (previous === "0.2.46") simulateOptIn()
  assert.equal(readFileSync(checksum, "utf8"), digest(bundle))
  run(test, ["--installed", folder])
  await uninstall()
  for (let i = 0; i < 30 && existsSync(folder); i++) await delay(100)
  assert.ok(!existsSync(folder), "Previous wizard assets not uninstalled")
  assert.ok(!existsSync(startupLink) && !existsSync(startInTray), "Upgrade left startup settings behind")
  console.log("PASS v%s upgrade, wizard launch and uninstall", previous)
}
// v0.2.24 could not rename a verified staging directory over a leftover
// Deploy/.wrangler tree. Exercise both a legacy upgrade and an incomplete UI.
const previousInstaller = resolve("artifacts", "MyLink-Setup-0.2.24-win-x64.exe")
for (const partial of [false, true]) {
  const before = leftovers()
  if (existsSync(previousInstaller)) {
    assert.equal(digest(previousInstaller), "bc53174191704d52c60376699c59119c57a566fb8d3d9fe843b39dde3d3a39f6")
    run(previousInstaller, ["/S", "/TEST"])
  } else install()
  const oldAsset = join(".wrangler", "personal-app", "assets", "index-OLD.js")
  mkdirSync(dirname(join(deploy, oldAsset)), { recursive: true })
  writeFileSync(join(deploy, oldAsset), "old application")
  if (partial) {
    // Launcher files alone must not cause the installer to skip the bundle.
    mkdirSync(join(deploy, "setup"))
    for (const file of ["node.exe", "setup/installed.mjs", "setup/service.mjs", "setup/cloudflare.mjs"])
      writeFileSync(join(deploy, file), "incomplete")
    rmSync(bundle)
    rmSync(checksum)
  }
  run(installer, ["/TEST", "/UPDATE"])
  assert.equal(digest(client), expected)
  assert.equal(readFileSync(checksum, "utf8"), digest(bundle))
  assert.deepEqual(leftovers(), before, "An update should not activate the wizard")
  const hash = readFileSync(checksum)
  writeFileSync(checksum, "0".repeat(64))
  assert.throws(() => run(client, ["--prepare-wizard"]), (error) => error.status === 1)
  assert.equal(readFileSync(join(deploy, oldAsset), "utf8"), "old application")
  assert.deepEqual(leftovers(), before, "Failed validation must not move existing files")
  writeFileSync(checksum, hash)
  run(test, ["--installed", folder])
  assert.ok(!existsSync(join(deploy, oldAsset)), "Old assets must not be included in new deployments")
  const added = leftovers().filter((name) => !before.includes(name))
  assert.equal(added.length, 1)
  const saved = join(backups, added[0])
  assert.equal(readFileSync(join(saved, oldAsset), "utf8"), "old application")
  assert.equal(readFileSync(profile, "utf8"), "preserve")
  await uninstall()
  assert.equal(readFileSync(join(saved, oldAsset), "utf8"), "old application")
  for (let i = 0; i < 30 && existsSync(folder); i++) await delay(100)
  assert.ok(!existsSync(folder), "Repair must allow a subsequent clean install")
  console.log("PASS on-demand repair, preserved old files and profile, partial launcher=%s", partial)
}
install("/WITHWIZARD")
assert.ok(existsSync(join(deploy, "node.exe")), "Missing wizard on explicit fresh install")
console.log("PASS fresh install with administrator opt-in")
install("/CLIENTONLY")
assert.ok(!existsSync(deploy), "Changing to client-only left deployment tools behind")
assert.ok(!existsSync(bundle) && !existsSync(checksum))
const keep = join(folder, "unrelated.txt")
writeFileSync(keep, "test")
writeFileSync(shortcut, "replaced shortcut")
simulateOptIn("--other-action")
const otherLink = digest(startupLink)
await uninstall()
assert.equal(digest(startupLink), otherLink, "Unrelated shortcut deleted")
assert.equal(readFileSync(shortcut, "utf8"), "replaced shortcut")
assert.equal(readFileSync(keep, "utf8"), "test")
console.log("PASS reinstall, remove optional tools, preserve unrelated files at uninstall")
if (dirname(root) === temp && realpathSync(root) === root)
  rmSync(root, { recursive: true, maxRetries: 6, retryDelay: 250 })
