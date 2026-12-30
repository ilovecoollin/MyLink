import { execFileSync } from "node:child_process"
import { createHash } from "node:crypto"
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
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"

process.chdir(fileURLToPath(new URL("../", import.meta.url)))
if (process.platform !== "win32" || process.arch !== "x64") throw Error("Build on Windows x64")
const pkg = JSON.parse(readFileSync("package.json", "utf8"))
const output = resolve("artifacts", "MyLink-Setup-" + pkg.version + "-win-x64.exe")
const artifacts = realpathSync("artifacts")
const stage = mkdtempSync(join(artifacts, "installer-"))
const deploy = join(stage, "Deploy")
const env = { ...process.env, WRANGLER_SEND_METRICS: "false" }
const run = (exe, args, cwd = process.cwd()) =>
  execFileSync(exe, args, { cwd, env, stdio: "inherit", windowsHide: true })

function compiler() {
  const explicit = env.MAKENSIS
  if (explicit) return resolve(explicit)
  for (const base of [env["ProgramFiles(x86)"], env.ProgramFiles]) {
    if (base && existsSync(join(base, "NSIS", "makensis.exe"))) return join(base, "NSIS", "makensis.exe")
  }
  const cache = join(env.LOCALAPPDATA, "electron-builder", "Cache")
  if (existsSync(cache)) {
    for (const name of readdirSync(cache)
      .filter((s) => s.startsWith("nsis-3."))
      .sort()
      .reverse()) {
      for (const sub of ["", ...readdirSync(join(cache, name))]) {
        const path = join(cache, name, sub, "makensis.exe")
        if (existsSync(path)) return path
      }
    }
  }
  throw Error("Install NSIS 3 or set MAKENSIS to the full path to makensis.exe")
}
const nsis = compiler()

function copy(source, target) {
  mkdirSync(dirname(target), { recursive: true })
  copyFileSync(source, target)
}
copy("artifacts/MyLink-win-x64/MyLink.exe", join(stage, "MyLink.exe"))
copy("windows/Graphics-LICENSE.txt", join(stage, "Graphics-LICENSE.txt"))
copy("windows/Audio-LICENSE.txt", join(stage, "Audio-LICENSE.txt"))
const sdk = env.DOTNET_ROOT || join(env.ProgramFiles, "dotnet")
for (const file of ["LICENSE.txt", "ThirdPartyNotices.txt"])
  copy(join(sdk, file), join(stage, "dotnet-" + file))
writeFileSync(join(stage, "dotnet-ThirdPartyNotices.txt"),
  "\n\nMyLink – BouncyCastle.Cryptography\n" + readFileSync("windows/BouncyCastle-LICENSE.txt","utf8"), {flag:"a"})

// Construct the runtime from a clean, locked npm install, never the developer's
// node_modules, .wrangler state, environment files, login data or source tree.
mkdirSync(deploy)
const deps = ["wrangler", "@napi-rs/keyring"]
const lock = JSON.parse(readFileSync("package-lock.json", "utf8"))
const runtime = {
  name: pkg.name,
  version: pkg.version,
  private: true,
  type: "module",
  dependencies: Object.fromEntries(deps.map((name) => [name, pkg.devDependencies[name]])),
}
// Keep the exact nested versions and integrity values selected by the main
// lockfile. npm ci also installs unreferenced entries left in the lockfile.
const packages = { "": runtime }
function include(parent, name) {
  let key = "node_modules/" + name
  while (parent) {
    if (lock.packages[parent + "/" + key]) {
      key = parent + "/" + key
      break
    }
    parent = parent.split("/node_modules/").slice(0, -1).join("/node_modules/")
  }
  if (packages[key]) return
  const entry = lock.packages[key]
  if (!entry?.integrity) throw Error("Missing locked dependency: " + key)
  packages[key] = entry
  for (const dep of Object.keys({ ...entry.dependencies, ...entry.optionalDependencies })) include(key, dep)
}
for (const dep of deps) include("", dep)
lock.packages = packages
writeFileSync(join(deploy, "package.json"), JSON.stringify(runtime))
writeFileSync(join(deploy, "package-lock.json"), JSON.stringify(lock))
run(
  process.execPath,
  [
    env.npm_execpath,
    "ci",
    "--ignore-scripts",
    "--include=optional",
    "--no-fund",
    "--no-audit",
    "--prefer-offline",
  ],
  deploy,
)
run(process.execPath, ["-e", "require('@napi-rs/keyring');require.resolve('wrangler')"], deploy)
for (const file of [
  "node_modules/@napi-rs/keyring-win32-x64-msvc/package.json",
  "node_modules/wrangler/wrangler-dist/cli.js",
  "node_modules/@esbuild/win32-x64/esbuild.exe",
]) {
  if (!existsSync(join(deploy, file))) throw Error("Missing " + file)
}
if (existsSync(join(deploy, "node_modules", "vite"))) throw Error("Unexpected build-time modules")
for (const file of [
  "setup/installed.mjs",
  "setup/authorization.mjs",
  "setup/service.mjs",
  "setup/cloudflare.mjs",
  "setup/isolated.env",
  "public/mark.svg",
  "worker/index.ts",
  "worker/desktop.ts",
  "worker/mail.ts",
  "worker/invites.ts",
  "shared/model.ts",
  "shared/collaboration.ts",
  "wrangler.jsonc",
])
  copy(file, join(deploy, file))
copy(process.execPath, join(deploy, "node.exe"))
const nodeLicense = join(dirname(process.execPath), "LICENSE")
if (existsSync(nodeLicense)) copy(nodeLicense, join(deploy, "LICENSE-Node.txt"))
else {
  const res = await fetch("https://raw.githubusercontent.com/nodejs/node/" + process.version + "/LICENSE")
  if (!res.ok) throw Error("Cannot obtain Node.js license")
  const bytes = Buffer.from(await res.arrayBuffer())
  if (bytes.length < 10000 || !bytes.includes("Node.js")) throw Error("Invalid Node.js license")
  writeFileSync(join(deploy, "LICENSE-Node.txt"), bytes)
}
const vite = ["node_modules/vite/bin/vite.js", "build"]
if (readdirSync("public").some((file) => !["mark.svg", "_headers"].includes(file)))
  throw Error("Review additional public assets before including them in the installer")
run(process.execPath, [...vite, "--outDir", join(deploy, ".wrangler", "personal-app")])
run(process.execPath, [
  ...vite,
  "--config",
  "setup/vite.config.mjs",
  "--outDir",
  join(deploy, ".wrangler", "setup-ui"),
])

// Delete only known application files. Leave other files, profiles and credentials intact.
const lines = []
function manifest(path) {
  for (const item of readdirSync(join(stage, path), { withFileTypes: true })) {
    const rel = join(path, item.name)
    if (/[$"\r\n]/.test(rel) || item.isSymbolicLink()) throw Error("Unsupported payload path: " + rel)
    if (item.isDirectory()) manifest(rel)
    else lines.push('Delete "$INSTDIR\\' + rel + '"')
  }
  lines.push('RMDir "$INSTDIR\\' + path + '"')
}
manifest("Deploy")
writeFileSync(join(stage, "remove.nsh"), "\uFEFF" + lines.join("\r\n") + "\r\n")
// Keep the offline wizard compressed until the teacher explicitly opens it.
// ZipFile includes the prebuilt .wrangler directories and empty directories.
run(
  join(env.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
  [
    "-NoProfile", "-NonInteractive", "-Command",
    "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem; " +
      "[IO.Compression.ZipFile]::CreateFromDirectory('Deploy','Deploy.zip')",
  ],
  stage,
)
const bundleHash = createHash("sha256").update(readFileSync(join(stage, "Deploy.zip"))).digest("hex")
writeFileSync(join(stage, "Deploy.sha256"), bundleHash)
console.log("Compiling", output)
run(nsis, [
  "/V2",
  "/INPUTCHARSET",
  "UTF8",
  "/DSTAGE=" + stage,
  "/DOUTFILE=" + output,
  "/DVERSION=" + pkg.version,
  resolve("installer/MyLink.nsi"),
])
console.log("Ready:", output)
console.log("SHA256:", createHash("sha256").update(readFileSync(output)).digest("hex"))
if (dirname(stage) === artifacts && realpathSync(stage) === stage)
  rmSync(stage, { recursive: true, maxRetries: 3 })
