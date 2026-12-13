# Test migration disposition

The legacy C++ suite contained 414 tests across 82 files. Tests for components
that were intentionally removed with the C++ tree (backtest, option analytics,
C++ channels/data stores, desktop plugins) are not portable and are replaced by
the `legacy-cpp` branch.

For the runtime that remains, behavior coverage now lives in:

| Area | Rust coverage |
|---|---|
| domain merge/state/stores | `rust/crates/tqsdk-domain/tests/*` |
| IPC frames/msgpack/golden corpus | `rust/crates/tqsdk-ipc/tests/*` |
| gateway hub/sim TD/TQ sequencing | `rust/crates/tqsdk-gateway/tests/*` |
| TQ websocket/PMD | `rust/crates/tqsdk-gateway/tests/tq_ws.rs` |
| CTP ABI/error paths | `ctp/tests/ctp_bridge_abi_test.cpp` |
| archive DuckDB/ticks/compaction | `rust/crates/tqsdk-archive/tests/native_db.rs` |
| serve REST/WS/risk | `rust/crates/tqsdk-serve/tests/*` |
| multi-account routing | `rust/crates/tqsdk-serve/tests/multi_account.rs` |
| node config/TLS | `rust/crates/tqsdk-node/src/config.rs` tests |
| contract golden/inventory | `rust/crates/tqsdk-contract*/tests/*` |

The active suite covers the retained runtime surface: config, IPC framing and
TLS, domain patches/stores, TQ/Sim/CTP gateway boundaries, serve REST/WS,
risk, archive persistence/compaction, multi-account routing, and node config.

Run all gates from the repository root:

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo fmt --all -- --check
cargo clippy --offline --all-targets -- -D warnings
cargo test --workspace --offline
ctest --test-dir build-ctp2 --output-on-failure
```
