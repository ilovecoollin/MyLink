import { expect, test } from "@playwright/test"

const a = "http://127.0.0.1:8795"
const b = "http://127.0.0.1:8796"
const invite = (url: string) => "local-test-only-registration-" + new URL(url).port

test("兩套 M1 服務各自管理登入、配對和裝置清單", async ({ playwright }) => {
  // A browser normally shares localhost cookies across ports. Give each client
  // its own cookie jar and explicitly test whether a copied cookie is accepted.
  const client = async (url: string) =>
    playwright.request.newContext({ baseURL: url, extraHTTPHeaders: { Origin: url } })
  const alice = await client(a)
  const bob = await client(b)
  const guestA = await client(a)
  const guestB = await client(b)
  try {
    const identity = { workspace: "同名工作區", name: "辦公室" }
    const wrong = await bob.post("/api/create", { data: { ...identity, invite: invite(a) } })
    expect(wrong.status()).toBe(403)
    const first = await alice.post("/api/create", { data: { ...identity, invite: invite(a) } })
    const second = await bob.post("/api/create", { data: { ...identity, invite: invite(b) } })
    expect(first.ok() && second.ok()).toBe(true)
    const { loginKey } = await first.json()
    const failedLogin = await guestB.post("/api/login", { data: { key: loginKey, name: "家中" } })
    expect(failedLogin.status()).toBe(401)
    const cookie = (await alice.storageState()).cookies.find((c) => c.name === "ml_session")
    expect(cookie).toBeDefined()
    const copied = await guestB.get("/api/me", { headers: { Cookie: "ml_session=" + cookie!.value } })
    expect(copied.status()).toBe(401)

    const { code } = await (await alice.post("/api/pair", { data: {} })).json()
    const join = { data: { code, name: "家中" } }
    expect((await guestB.post("/api/join", join)).status()).toBe(401)
    expect((await guestA.post("/api/join", join)).ok()).toBe(true)
    const listA = (await (await alice.get("/api/me")).json()).devices
    const listB = (await (await bob.get("/api/me")).json()).devices
    expect(listA.map((d: { name: string }) => d.name)).toEqual(["辦公室", "家中"])
    expect(listB.map((d: { name: string }) => d.name)).toEqual(["辦公室"])
  } finally {
    await Promise.all([alice, bob, guestA, guestB].map((ctx) => ctx.dispose()))
  }
})
