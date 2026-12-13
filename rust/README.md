# Rust workspace

Runtime crates:

- `tqsdk-ipc` — frozen IPC frames and typed command/service bodies
- `tqsdk-domain` — quote/kline/tick/scalar state and patches
- `tqsdk-catalog` — symbol.json, continuous table, and trading calendar
- `tqsdk-gateway` — TQ, Sim, and CTP gateway implementations
- `tqsdk-node` — node process and runtime wiring
- `tqsdk-serve` — REST/WS actor
- `tqsdk-archive` — native archive daemon, DuckDB, TQ history, tick collector

Contract tooling:

- `tqsdk-contract` (contract fixtures only)

## CTP link requirement

`tqsdk-gateway/build.rs` locates `libtqsdk_ctp_bridge` from:

1. `TQSDK_CTP_BRIDGE_LIB_DIR`
2. `build-ctp2/`
3. `build-ctp/`
4. `build/`

It emits link-search/link-lib/RPATH directives. Build the C++ bridge first.

## Commands

Run from the repository root:

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo fmt --all -- --check
cargo clippy --offline --all-targets -- -D warnings
cargo test --offline
```
