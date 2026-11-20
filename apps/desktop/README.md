# TQSDK Board Desktop

Tauri 2 shell for the existing `web/` SolidJS UI.

```bash
# install Tauri CLI
pnpm install

# development: Tauri starts the Vite dev server via beforeDevCommand
pnpm dev

# package: copy sidecars first, then build Debian/RPM bundles
../../scripts/package_desktop.sh
pnpm build
```

The shell starts the C++ sidecars, generates a per-process loopback bearer
token, injects the API endpoint/token into the WebView, and routes browser REST
through a small Rust bridge. WebSocket market data remains a direct loopback
connection.

Sidecar discovery:

1. `TQSDK_GW_BIN` / `TQSDK_NODE_BIN`;
2. `src-tauri/resources/bin/tqsdk-gw` / `tqsdk-node`;
3. app-data `bin/`.

Set `TQSDK_DESKTOP_CONFIG_DIR` to use external live config (`gw.toml` and
`node.toml`) instead of the bundled SimTd template. The app data directory
contains `config/`, `extensions/`, `logs/`, and diagnostic files.

See [docs/DESKTOP.md](../../docs/DESKTOP.md) and
[docs/WASM_EXTENSIONS.md](../../docs/WASM_EXTENSIONS.md).
