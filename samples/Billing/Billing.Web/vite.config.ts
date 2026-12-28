import path from "node:path"
import {elarionUiModules} from "@swimmesberger/elarion-contributions/vite"
import {appVersionFile} from "@swimmesberger/elarion-pwa/vite"
import tailwindcss from "@tailwindcss/vite"
import react from "@vitejs/plugin-react"
import {defineConfig} from "vite"

// The pipeline passes the stamp of the build; a build by hand is "dev". It is in the bundle and in /app-version.json, so that an
// open page can ask whether a newer one is deployed (src/lib/updates.ts).
const version = process.env.APP_VERSION?.trim() || "dev"

export default defineConfig({
  // elarionUiModules finds the packaged UI modules among the dependencies (here @billing-sample/help and
  // @acme/time-tracking, by the "elarion" marker in their package.json), serves them as virtual:elarion-ui-modules, and adds them to Tailwind's
  // sources in src/index.css.
  plugins: [elarionUiModules(), appVersionFile({version, define: "__APP_VERSION__"}), react(), tailwindcss()],
  resolve: {
    alias: {"@": path.resolve(import.meta.dirname, "./src")},
    // Hook-using libraries must resolve to this app's single React instance, and the UI packages to its one
    // QueryClient context and one contributions package. This matters beyond the symlinked file: install used
    // here: Vite's dep optimizer has pre-bundled a second React for published installs of
    // @swimmesberger/elarion-contributions too, which surfaces as "Invalid hook call" at the first
    // useContributions. Keep the dedupe (and see the Vite note in the frontend-modules concept doc).
    dedupe: [
      "react",
      "react-dom",
      "@tanstack/react-router",
      "@tanstack/react-query",
      "@swimmesberger/elarion-contributions",
      "@swimmesberger/elarion-ui-headless",
      "@swimmesberger/elarion-ui",
      "lucide-react",
      "zod",
    ],
  },
  optimizeDeps: {
    // Pre-bundle the packages and the app's React in the same optimization pass, so subpath exports
    // discovered late (deep in the module graph) never get their own React copy.
    include: [
      "@swimmesberger/elarion-contributions",
      "@swimmesberger/elarion-contributions/react",
      "@swimmesberger/elarion-contributions/tanstack-router",
      "@swimmesberger/elarion-ui-headless",
      "@swimmesberger/elarion-ui-headless/react",
      "@swimmesberger/elarion-ui-headless/tanstack-router",
      "@swimmesberger/elarion-ui",
    ],
  },
})
