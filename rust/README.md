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
2. `build-backend/`
3. `build-ctp2/`
4. `build-ctp/`
5. `build/`

It emits link-search/link-lib/RPATH directives. Build the C++ bridge first.
`tqsdk-node/build.rs` also adds a runtime search path so node integration
tests can load the bridge when they link the gateway crate.

## Commands

Run from the repository root:

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-backend"
cargo fmt --all -- --check
cargo clippy --offline --all-targets -- -D warnings
cargo test --offline
duckdb --version   # required by tqsdk-archive native/HTTP tests
```

## Coverage

Install `cargo-llvm-cov` and `llvm-tools-preview`, then run:

```bash
./scripts/coverage.sh
```

The script writes `coverage/summary.txt` and `coverage/lcov.info`. CI runs the
same coverage gate after CTest and workspace tests.
