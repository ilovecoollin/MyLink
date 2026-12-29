import { defineConfig } from "vite"
import vue from "@vitejs/plugin-vue"

export default defineConfig({
  root: "setup/ui",
  plugins: [vue()],
  publicDir: "../../public",
  envDir: false,
  build: { outDir: "../../.wrangler/setup-ui", emptyOutDir: true },
})
