import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Three pages, one bundle each, so their weights can be compared; served by the spike's server under /alt/.
export default defineConfig({
  plugins: [react()],
  base: "/alt/",
  build: { rolldownOptions: { input: { copilotkit: "copilotkit.html", assistant: "assistant.html", baseline: "baseline.html" } } },
});
