import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// One page per build, for its weight alone (PAGE=copilotkit|assistant|baseline).
const page = process.env.PAGE!;
export default defineConfig({
  plugins: [react()],
  build: { outDir: `size/${page}`, emptyOutDir: true, rolldownOptions: { input: `${page}.html` } },
});
