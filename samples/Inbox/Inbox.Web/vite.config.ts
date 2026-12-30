import {elarionUiModules} from "@swimmesberger/elarion-contributions/vite"
import tailwindcss from "@tailwindcss/vite"
import react from "@vitejs/plugin-react"
import {defineConfig} from "vite"

export default defineConfig({
  // elarionUiModules finds the packages' pages among the dependencies and serves them as virtual:elarion-ui-modules.
  plugins: [elarionUiModules(), react(), tailwindcss()],
  resolve: {
    // The pages come from packages: they must use this application's one React, router and query client.
    dedupe: [
      "react", "react-dom", "@tanstack/react-router", "@tanstack/react-query", "@swimmesberger/elarion-contributions",
      "@swimmesberger/elarion-ui-headless", "@swimmesberger/elarion-ui", "lucide-react", "zod",
    ],
  },
  // `npm run dev` serves the web UI itself and passes the operations on to the host, which needs no built web UI for that.
  server: {proxy: {"/rpc": "http://localhost:5240"}},
})
