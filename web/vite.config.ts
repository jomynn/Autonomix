import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// The built UI is served by the API from its wwwroot. In dev, /api and /hub go to the loopback API.
export default defineConfig({
  plugins: [react()],
  build: { outDir: "../src/Autonomix.Api/wwwroot", emptyOutDir: true },
  server: {
    host: "127.0.0.1",
    port: 5173,
    proxy: { "/api": "http://127.0.0.1:5199", "/hub": { target: "http://127.0.0.1:5199", ws: true } },
  },
});
