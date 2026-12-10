import {defineConfig} from "vitest/config"

export default defineConfig({
  resolve: {
    // The headless package is linked from the repository and has its own node_modules: the components and the
    // hooks must share one React, one QueryClient context and one contributions package.
    dedupe: ["react", "react-dom", "@tanstack/react-query", "@swimmesberger/elarion-contributions"],
  },
  test: {
    environment: "jsdom",
    setupFiles: ["./tests/setup.ts"],
  },
})
