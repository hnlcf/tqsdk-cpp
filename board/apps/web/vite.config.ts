import { defineConfig } from "vite";
import solid from "vite-plugin-solid";

const apiTarget = process.env.VITE_PROXY_TARGET ?? "http://127.0.0.1:18081";
const adminTarget = process.env.VITE_ADMIN_TARGET ?? "http://127.0.0.1:18084";

export default defineConfig({
  plugins: [solid()],
  server: {
    host: "127.0.0.1",
    port: 5173,
    proxy: {
      "/api": {
        target: apiTarget,
        changeOrigin: true,
        ws: true,
        rewrite: (path) => path.replace(/^\/api/, ""),
      },
      "/admin-api": {
        target: adminTarget,
        changeOrigin: true,
        rewrite: (path) => path.replace(/^\/admin-api/, ""),
      },
    },
  },
  build: {
    target: "es2022",
    sourcemap: true,
  },
});
