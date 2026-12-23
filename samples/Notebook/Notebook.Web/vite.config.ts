import react from "@vitejs/plugin-react"
import {defineConfig} from "vite"

export default defineConfig({
  plugins: [react()],
  // `npm run dev` serves the web UI itself and passes the operations on to the host, which needs no built web UI for that.
  server: {proxy: {"/rpc": "http://localhost:5230"}},
})
