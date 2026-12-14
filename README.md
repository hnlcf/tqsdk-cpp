# TqSdk Rust + minimal CTP bridge

This repository is the post-C++-migration tree.

The only C++ code left is a self-contained CTP bridge; all business state,
data merging, HTTP/WebSocket serving, archive, and TQ integration live in Rust.

## Layout

```text
CMakeLists.txt              workspace/build wrapper
Cargo.toml                 Rust workspace root
Cargo.lock                 Rust lockfile
ctp/                        CTP-only C++ subtree
  CMakeLists.txt
  include/tqsdk/ctp_bridge.h
  src/ctp_bridge.cpp
  tests/ctp_bridge_abi_test.cpp
  third_party/ctp/

rust/
  crates/tqsdk-ipc/         IPC frame/body/sequence + TLS/mTLS
  crates/tqsdk-tq/          shared TQ WebSocket/protocol/normalize/history/mock
  crates/tqsdk-domain/      quotes, klines, ticks, typed deltas, trading state
  crates/tqsdk-catalog/     symbol/continuous/holiday atomic catalog downloader
  crates/tqsdk-gateway/     TQ / Sim / CTP gateway + replay hub + FFI
  crates/tqsdk-agent/       local UDS / remote mTLS gateway lifecycle agent
  crates/tqsdk-node/        node runtime, shared-MD + per-account-TD, dynamic admin/registry
  crates/tqsdk-serve/       REST + WebSocket actor, trading, risk, tasks
  crates/tqsdk-archive/     native archive daemon / DuckDB v3 / jobs / ticks
  crates/tqsdk-contract/    frozen contract inventory checks

deploy/systemd/             user systemd unit templates
contracts/                  Rust contract fixtures
config/                     deployment config (local overrides stay uncommitted)
board/                      web/desktop frontend
docs/                       current bridge/architecture/operations docs
scripts/                    build, deploy, smoke and CTP helpers
```

## One-shot backend build

```bash
./scripts/build_backend.sh              # release build
./scripts/build_backend.sh --test       # build + CTest + cargo test
./scripts/build_backend.sh --debug --clean
```

Output is `dist/backend/` with binaries, CTP bridge, CTP runtime libs, and the
C ABI header. The script finds vcpkg via `VCPKG_ROOT`, `./vcpkg`, or common
local locations; set `VCPKG_TOOLCHAIN_FILE` to override.

## Deploy

```bash
./scripts/build_backend.sh --release --test
./scripts/deploy_backend.sh --dry-run
./scripts/deploy_backend.sh --install-units
```

The deploy script is manager-mode only: it validates staged configs
(`--check-config`), seeds missing `node.toml`/`agent.toml`/`archive.toml` from
examples at `0600`, hardens `config/` (`0700`) and `run/` (`0700`), backs up
current `bin/` and `lib/`, installs/updates user systemd templates, restarts
`tqsdk-agent`/`tqsdk-node`/`tqsdk-archived`, verifies node/archive health and
agent activity, and automatically rolls back binaries if verification fails.
The legacy single-gateway `gw.toml`/`tqsdk-gw.service` deployment and combined
node runtime have been removed.

## Build

### 1. CTP bridge

```bash
cmake -S . -B build-ctp2 -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE="$VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" \
  -DVCPKG_MANIFEST_MODE=ON
cmake --build build-ctp2 -j
ctest --test-dir build-ctp2 --output-on-failure
```

The bridge links only CTP SDK + nlohmann-json.

### 2. Rust

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo test --offline
cargo clippy --offline --all-targets -- -D warnings
cargo fmt --all -- --check
```

Integration tests cover split shared-MD/multi-TD routing, dynamic host/
gateway/account admin API, IPC mTLS identity/controller leases, local agent
supervision (token_file, log rotation, orphan cleanup, metrics), remote mTLS
agent control, admin token rotation/audit/metrics/HTTPS mTLS, archive DuckDB
v3 history/jobs/tick service, archive metrics/DuckDB export backup, archive
node-shared-MD tick feed, atomic risk reservations, tasks and transfer
idempotency/limits. Archive native tests require the `duckdb` CLI
(`TQSDK_DUCKDB_BIN` can override it). Coverage is available via
`./scripts/coverage.sh` after installing `cargo-llvm-cov`.

The gateway binary links `libtqsdk_ctp_bridge.so` at build time; there is no
`dlopen`/`libloading` fallback. A missing bridge library fails the Rust build.

Manager-mode gateways are created through the node admin API and managed by
`tqsdk-agent`; CTP credentials live only in agent `0600` state/config files.
Remote agents and gateways use mTLS; `scripts/gen_mtls_certs.sh` generates or
rotates a local static PKI. Managed and remote gateway topology, dynamic
account API, admin security and archive positioning are documented in
`docs/REMOTE_GATEWAYS.md`; the Chinese deployment/operations guide and config
set are in `docs/REMOTE_GATEWAYS_GUIDE.md`, `config/node.manager.toml.example`
and `config/manager/`.

## Run (development)

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo run --offline -p tqsdk-node --bin tqsdk-node -- -c config/node.manager.toml.example --check-config
cargo run --offline -p tqsdk-agent --bin tqsdk-agent -- -c config/agent.toml.example --check-config
```

Deployment configurations are created under the deployment directory (default
`/home/hnlcf/Applications/tqsdk`) and are intentionally untracked. Do not commit
real tokens or credentials; see the example configuration set under `config/`.

## Current status

- CTP bridge: raw SPI, GB18030→UTF-8, structured errors, ABI version 1,
  clean stop/join on shutdown
- Rust: typed domain with incremental deltas, shared TQ crate, resilient
  gateway/node IPC with replay/resume/identity/controller leases, shared MD +
  multiple TD gateway topology, dynamic host/gateway/account admin API with
  token_file hot rotation/audit log/Prometheus metrics/HTTPS mTLS, hardened
  local UDS / remote mTLS gateway agent (log rotation, orphan cleanup,
  metrics, systemd supervision option), per-account actor serve with atomic
  risk reservations and bounded WS backpressure, archive DuckDB v3 jobs/ticks
  with HTTPS/mTLS, Prometheus metrics, DuckDB export backups, single-writer
  guard and node-shared-MD tick source
- Operational: `/healthz`, `/readyz`, `/metrics`, `/capabilities`, admin CLI
  (`scripts/tqsdk_admin.py`), alert journal/webhook, multi-account soak/
  reconcile/infra/acceptance tests, staged manager-only deploy with rollback
- CTP real-front integration and long-running soak are still external
  environment tests; run them against the real account before production.
  See `docs/REFACTOR_STATUS.md` for the complete status and explicit
  limitations.
