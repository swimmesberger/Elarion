import {defineConfig} from "vitest/config"

export default defineConfig({
  resolve: {
    // The UI packages are linked from the repository: the pages, the hooks and the components must share one React,
    // one QueryClient context and one contributions package.
    dedupe: ["react", "react-dom", "@tanstack/react-query", "@swimmesberger/elarion-contributions"],
  },
  test: {
    environment: "jsdom",
    setupFiles: ["./tests/setup.ts"],
    testTimeout: 30_000,
  },
})
