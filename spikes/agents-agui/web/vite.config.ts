import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// The spike's server serves dist/ itself, so the page and /agui share one origin.
export default defineConfig({ plugins: [react()], base: "/app/" });
