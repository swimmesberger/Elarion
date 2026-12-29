import path from "node:path"
import {defineConfig} from "vitest/config"

export default defineConfig({
  resolve: {
    alias: {"@": path.resolve(import.meta.dirname, "./src")},
    // As in vite.config.ts: the linked UI packages share the app's one React, router, QueryClient context and contributions.
    dedupe: ["react", "react-dom", "@tanstack/react-query", "@tanstack/react-router", "@swimmesberger/elarion-contributions"],
  },
  test: {environment: "jsdom"},
})
