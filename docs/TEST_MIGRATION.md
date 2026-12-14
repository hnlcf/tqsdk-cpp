# Test migration disposition

The legacy C++ suite contained 414 tests across 82 files. Tests for components
that were intentionally removed with the C++ tree (backtest, option analytics,
C++ channels/data stores, desktop plugins) are not portable and are replaced by
the `legacy-cpp` branch.

For the runtime that remains, behavior coverage now lives in:

| Area | Rust/C++ coverage |
|---|---|
| domain typed merge/deltas/stores | `rust/crates/tqsdk-domain/tests/*` + module tests |
| IPC frames/msgpack/golden corpus | `rust/crates/tqsdk-ipc/tests/golden_msgpack.rs` |
| IPC TLS/mTLS certificates | `rust/crates/tqsdk-ipc/tests/mtls.rs` + `tests/fixtures/tls/` |
| TQ WS/protocol/proxy/normalize/history | `rust/crates/tqsdk-tq/src/*` tests |
| gateway hub/sim TD/TQ protocol | `rust/crates/tqsdk-gateway/tests/*` + module tests |
| TQ reconnect MD/TD sessions | `rust/crates/tqsdk-gateway/src/{md,tq_td}.rs` tests |
| CTP ABI/order state | `ctp/tests/ctp_bridge_abi_test.cpp` + `ctp/src/order_state.h` |
| archive DuckDB v3/upsert/ticks/compact | `rust/crates/tqsdk-archive/tests/native_db.rs` |
| archive HTTP/jobs/cancel/ticks/service | `rust/crates/tqsdk-archive/tests/http_api.rs` |
| serve REST/WS/risk/trading/tasks | `rust/crates/tqsdk-serve/tests/{readonly_surface,risk,trading_ops}.rs` |
| multi-account routing | `rust/crates/tqsdk-serve/tests/multi_account.rs` + `rust/crates/tqsdk-node/tests/multi_account.rs` |
| node config/TLS/reconnect/desired subs | `rust/crates/tqsdk-node/src/*` tests + `tests/reconnect.rs` |
| catalog atomic refresh/download | `rust/crates/tqsdk-catalog/tests/download.rs` |
| contract golden/inventory | `rust/crates/tqsdk-contract/tests/*` |

The active suite covers config, IPC framing and mTLS, domain incremental
patches, gateway hub replay/Sim/CTP/TQ adapters and mock reconnects, serve
REST/WS/trading/tasks/risk/transfer idempotency/unsupported endpoints, archive
schema migration/upsert/compaction/jobs/cancel/resume/HTTP/tick service,
multi-account two-gateway routing, node catalog/config/reconnect/resubscribe and
contract inventory.

## Requirements

- C++ bridge built first (`./scripts/build_backend.sh --test` or
  `./scripts/build_backend.sh --release`).
- `duckdb` CLI on `PATH` (`TQSDK_DUCKDB_BIN` can override it); archive native
  and HTTP tests need it.
- CTest tests are configured when CMake runs with `-DTQSDK_BUILD_TESTS=ON`
  (done automatically by `scripts/build_backend.sh --test`).

Run all gates from the repository root:

```bash
./scripts/build_backend.sh --release --test --jobs "$(nproc)"
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-backend"
cargo fmt --all -- --check
cargo clippy --offline --workspace --all-targets -- -D warnings
cargo test --workspace --offline
ctest --test-dir build-backend --output-on-failure
```

Coverage requires `cargo-llvm-cov` and the `llvm-tools-preview` component:

```bash
rustup component add llvm-tools-preview
cargo install cargo-llvm-cov --locked
./scripts/coverage.sh
# reports coverage/summary.txt and coverage/lcov.info
```

CI installs the DuckDB CLI and runs the same format, lint, CTest, workspace
test, and coverage gates; release workflow also runs `build_backend.sh --test`.
