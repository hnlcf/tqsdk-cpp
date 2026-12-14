# Rust workspace

Runtime crates:

- `tqsdk-ipc` — frozen IPC frames, typed command/service bodies, TLS/mTLS,
  sequence/epoch/resume protocol
- `tqsdk-tq` — shared TQ WebSocket transport (HTTP/SOCKS proxy support), typed
  TQ protocol, quote normalization, history client and test mock
- `tqsdk-domain` — typed quote/kline/tick/trading state with lightweight
  incremental deltas and patches
- `tqsdk-catalog` — atomic `symbol.json`, continuous table and trading calendar
  refresh with shared HTTP agent and refresh serialization
- `tqsdk-gateway` — TQ, Sim, and CTP gateway adapters, replay hub, session IPC
  server, gateway identity/controller lease and CTP C ABI bridge
- `tqsdk-agent` — local UDS / remote mTLS gateway lifecycle agent, generated
  gateway config, log rotation, orphan cleanup, process/systemd supervision,
  metrics and secret-safe status API
- `tqsdk-node` — node process, shared-MD + per-account-TD runtimes, dynamic
  registry/admin API (audit/metrics/TLS), reconnect/resume and graceful shutdown
- `tqsdk-serve` — REST/WS actor, trading/tasks, atomic risk reservations,
  archive fallback and metrics
- `tqsdk-archive` — native archive daemon: DuckDB schema v3, Parquet tick
  partitions, TQ history jobs, job control, HTTP/HTTPS/mTLS API, Prometheus
  metrics, DuckDB export backups, single-writer guard and optional node-shared
  MD tick feed

Contract tooling:

- `tqsdk-contract` (contract fixtures/golden corpus)
- `tqsdk-contract-diff` (inventory/golden drift checker)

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
cargo clippy --offline --workspace --all-targets -- -D warnings
cargo test --workspace --offline
duckdb --version   # required by tqsdk-archive native/HTTP tests
```

Full build/test/deploy:

```bash
./scripts/build_backend.sh --release --test --jobs "$(nproc)"
./scripts/deploy_backend.sh --dry-run
./scripts/deploy_backend.sh --install-units
```

`deploy_backend.sh` is manager-mode only: validates staged configs, hardens
config/run permissions (`0600` files / `0700` dirs), keeps backups, installs
and restarts manager/live-test user units, checks node/archive health and
agent activity, and rolls back automatically when health fails. Systemd
templates live under `deploy/systemd/`.

See `docs/REMOTE_GATEWAYS.md` for the shared-MD + multiple-TD topology,
dynamic host/gateway/account API, agent mTLS control plane, controller lease
rules and archive positioning. The Chinese deployment/usage guide and new
local config set are in `docs/REMOTE_GATEWAYS_GUIDE.md`, `config/node.manager.toml.example`
and `config/manager/`.

## Coverage

Install `cargo-llvm-cov` and `llvm-tools-preview`, then run:

```bash
./scripts/coverage.sh
```

The script writes `coverage/summary.txt` and `coverage/lcov.info`. CI runs the
same coverage gate after CTest and workspace tests.
