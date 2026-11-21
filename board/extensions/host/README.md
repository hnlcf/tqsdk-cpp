# Rust workspace

Rust code for the desktop extension host. It is independent of Tauri so the
same registry/sandbox can be used by a future headless node or backtest daemon.

```text
crates/
  tqsdk-wasm-abi/         TQW1/TQW2 wire formats and manifest types
  tqsdk-wasm-host/        wasmtime, manifest/registry, SHA-256/Ed25519
  tqsdk-strategy-sdk/     strategy event/action SDK
  tqsdk-extension-cli/    hash/validate CLI
```

```bash
cargo test --workspace
cargo clippy --workspace --all-targets -- -D warnings

cargo run -p tqsdk-extension-cli -- hash ../../apps/web/public/plugins/ema6/ema6.wasm
cargo run -p tqsdk-extension-cli -- validate ../../apps/web/public/plugins/ema6
```

The browser indicator SDK remains at `../indicator-sdk`.
The native host intentionally rejects WASM modules with imports.
