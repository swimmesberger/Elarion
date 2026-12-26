import {defineConfig} from "vitest/config"

export default defineConfig({
  resolve: {
    // The headless package is linked from the repository and has its own node_modules: the components and the
    // hooks must share one React, one QueryClient context and one contributions package.
    dedupe: ["react", "react-dom", "@tanstack/react-query", "@swimmesberger/elarion-contributions"],
  },
  test: {
    environment: "jsdom",
    // Vitest reads a stylesheet as empty unless it is named: the contrast test computes from the theme.
    css: {include: [/theme\.css/]},
    setupFiles: ["./tests/setup.ts"],
  },
})
