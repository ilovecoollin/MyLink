// Local-only Wrangler entry point. Never part of the installer or production Worker.
import { upgradeDesktopSessions } from "../worker/desktop"
import app, { Registry as PersonalRegistry } from "../worker/index"
export class Registry extends PersonalRegistry {
  constructor(ctx: DurableObjectState, env: any) {
    super(ctx, {
      ...env,
      OWNER_MAIL: {
        send: async (mail: any) => {
          if (await ctx.storage.get("test-fail"))
            throw Object.assign(Error("private details"), { code: "E_RECIPIENT_NOT_ALLOWED" })
          if (mail.to !== "teacher@example.com" || mail.from !== "mylink@fixture.workers.dev")
            throw Error("Unexpected address")
          await ctx.storage.put("test-mail", mail.text)
        },
      },
    })
  }
  override async fetch(req: Request) {
    const url = new URL(req.url)
    if (url.hostname === "127.0.0.1" && url.pathname === "/fixture") {
      if (req.method === "POST") {
        if (url.searchParams.has("upgrade")) {
          const list = await req.json<string[]>()
          const approval = [this.env.PERSONAL_INSTANCE, Date.now(), ...list].join(",")
          upgradeDesktopSessions(this.ctx.storage.sql, this.env.PERSONAL_INSTANCE!, this.env.LOGIN_EMAIL_HASH!, approval)
        }
        this.ctx.storage.sql.exec("DELETE FROM email_limit")
        await this.ctx.storage.put("test-fail", url.searchParams.has("fail"))
        await this.ctx.storage.delete("test-mail")
      }
      return Response.json((await this.ctx.storage.get("test-mail")) ?? "")
    }
    return super.fetch(req)
  }
}
export default {
  fetch(req: Request, env: any) {
    if (new URL(req.url).hostname !== "127.0.0.1") return new Response(null, { status: 403 })
    return new URL(req.url).pathname === "/fixture"
      ? env.REGISTRY.getByName("pilot").fetch(req)
      : app.fetch(req, env)
  },
}
