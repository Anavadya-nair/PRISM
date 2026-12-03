import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

// In development the API runs on :5080; the dev server proxies /api so the browser sees one origin.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  build: { chunkSizeWarningLimit: 1000 },
  server: {
    port: 5173,
    proxy: { "/api": { target: process.env.PRISM_API ?? "http://localhost:5080", changeOrigin: true } },
  },
});
