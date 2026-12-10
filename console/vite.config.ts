import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

// The gateway serves the built console from its wwwroot, on the same origin as the admin API, so no CORS is needed.
// In development the Vite server forwards the API to the compose gateway (8090); set TOLLGATE_GATEWAY for `dotnet run` (5090).
const gateway = process.env.TOLLGATE_GATEWAY ?? "http://localhost:8090";

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    port: 5174,
    strictPort: true,
    proxy: { "/admin": gateway, "/v1": gateway },
  },
  build: {
    outDir: "dist",
    sourcemap: false,
    chunkSizeWarningLimit: 800,
  },
});
