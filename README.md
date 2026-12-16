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

deploy/systemd/             user systemd unit templates (core + backup/retention/compact/cert/web)
deploy/prometheus/          example scrape config and alerting rules
contracts/                  Rust contract fixtures
config/                     deployment config (local overrides stay uncommitted)
board/                      SolidJS web console + native frontend (native untouched)
docs/                       current bridge/architecture/operations docs + OpenAPI specs
scripts/                    build, deploy, web gateway, ops, smoke and CTP helpers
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
pnpm --dir board typecheck && pnpm --dir board test && pnpm --dir board build
./scripts/deploy_backend.sh --dry-run
./scripts/deploy_backend.sh --install-units
```

The deploy script is manager-mode only: it validates staged configs
(`--check-config`), seeds missing `node.toml`/`agent.toml`/`archive.toml` from
examples at `0600`, hardens `config/` (`0700`) and `run/` (`0700`), backs up
current `bin/`/`lib/`/`web/`, installs/updates user systemd templates
(including `tqsdk-web.service`, ops backup/retention/compaction/cert timers and
live test units), restarts `tqsdk-agent`/`tqsdk-node`/`tqsdk-archived`/`tqsdk-web`,
verifies node/archive/web health and agent activity, and automatically rolls
back binaries/web if verification fails. The web bundle is copied from
`board/apps/web/dist` to `<install>/web` and served by
`bin/tqsdk_web.py` on loopback `127.0.0.1:18085`, proxying `/api/*` to node
and `/admin-api/*` to admin; use an SSH tunnel/VPN/TLS reverse proxy for remote
access. The legacy single-gateway `gw.toml`/`tqsdk-gw.service` deployment and
combined node runtime have been removed.

Ops timers are installed by `--install-units`; enable them once per deployment:

```bash
systemctl --user enable --now tqsdk-archive-backup.timer tqsdk-retention.timer \
  tqsdk-archive-compact.timer tqsdk-archive-update.timer tqsdk-cert-rotate.timer \
  tqsdk-live-acceptance-readonly.timer tqsdk-live-manager-smoke.timer
```

When a V2RayN anytls profile database is present, `scripts/gen_singbox_pool.py`
generates `config/singbox-pool.json` with per-node mixed inbounds plus sharded
`urltest` failover groups on `127.0.0.1:10820..10827` (probed against
`https://openmd.shinnytech.com/` by default; add `--node-failover` to route the
per-node ports through the same failover groups); the deploy script installs
the optional `tqsdk-singbox-pool.service` template (set `TQSDK_SINGBOX_BIN` if
sing-box is not under the default V2RayN path).

Prometheus examples are copied to `<install>/prometheus/` and tracked under
`deploy/prometheus/tqsdk-scrape.example.yml` / `tqsdk-alerts.rules.yml`.

Monitoring stack deployment and verification (Prometheus + Alertmanager +
Grafana, loopback `9090`/`9093`/`3000`, Grafana admin password stored at
`<install>/monitoring/grafana/admin.password`):

```bash
./scripts/deploy_monitoring.sh --home /home/hnlcf/Applications/tqsdk \
  [--proxy http://127.0.0.1:10809]
```

The monitoring deployment also installs the Alertmanager webhook recorder
(`127.0.0.1:9094`) and the ops metrics exporter (`127.0.0.1:9095`) exposing
`tqsdk_ops_*` disk, archive footprint, local/offsite backup age and manifest,
certificate expiry, tick compaction status, proxy pool listening ports and
scheduled archive update status metrics.

Archive backups now write/verify `SHA256SUMS` and can sync to an offsite
directory or rclone remote configured in `<install>/config/backup.env` (see
`config/backup.env.example`). Retention prunes ticks older than `--tick-days`
(default 180), enforces `--tick-max-gb` capacity (default 20 GiB, oldest files
first while keeping the newest) and a disk free floor; weekly
`tqsdk-archive-compact.timer` runs `run_archive_compact.sh` to merge small tick
parquet partitions through the archive `compact_ticks` job and records
`logs/archive_compact/last-run.json`. Daily `tqsdk-archive-update.timer` runs
`run_archive_update.sh` to submit a priority incremental `update` job, wait for
it, then derive `10m`/`1M`/`3M`/`12M` periods; it skips when another archive job
is active and records `logs/archive_update/last-run.json`.

## API documentation (OpenAPI 3.1)

All external HTTP APIs (node public, node admin, gateway agent, archive),
the WebSocket `/stream` protocol and internal gateway IPC contract are
described in one unified OpenAPI 3.1 specification:

- `docs/openapi/tqsdk.openapi.yaml` / `docs/openapi/tqsdk.openapi.json`
- served live at `http://127.0.0.1:18081/openapi.json`, `/openapi.yaml` and
  interactive `/docs` (Swagger UI; also reachable through web `/api/openapi.json`)
- generator/validation: `python3 scripts/generate_openapi.py` and
  `python3 scripts/test_openapi.py -v`; details in `docs/openapi/README.md`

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
agent control, admin token rotation/audit/metrics/HTTPS mTLS/CORS, archive
DuckDB v3 history/jobs/tick service, archive metrics/DuckDB export backup
retention/offline restore, archive node-shared-MD tick feed, Black-Scholes/CRR
option pricing/IV plus option chain/analytics/surface APIs, atomic risk
reservations, tasks and persisted transfer idempotency/limits. Archive native
tests require the `duckdb` CLI (`TQSDK_DUCKDB_BIN` can override it). News:
`./scripts/ci_manager_smoke.sh` runs the local multi-gateway fixture smoke,
`python3 scripts/test_tqsdk_alert.py` / `test_tqsdk_retention.py` test ops
scripts, and `pnpm --dir board test` runs web unit tests. Coverage is available
via `./scripts/coverage.sh` after installing `cargo-llvm-cov`.

The gateway binary links `libtqsdk_ctp_bridge.so` at build time; there is no
`dlopen`/`libloading` fallback. A missing bridge library fails the Rust build.

Manager-mode gateways are created through the node admin API and managed by
`tqsdk-agent`; CTP credentials live only in agent `0600` state/config files.
Remote agents and gateways use mTLS; `scripts/gen_mtls_certs.sh` supports local
PKI generation plus remote CSR issuance/signing, `scripts/rotate_mtls_certs.sh`
renews near-expiry leaves preserving SANs, and `scripts/tqsdk_cert_status.py`
reports expiry to the infra monitor. NATed hosts can use the supported SSH
reverse-tunnel helper `scripts/reverse_ssh_tunnel.sh` (or VPN/WireGuard); a
native node-initiated reverse gateway transport is not implemented. Managed and
remote gateway topology, dynamic account API, admin security and archive
positioning are documented in `docs/REMOTE_GATEWAYS.md`; the Chinese
deployment/operations guide and config set are in
`docs/REMOTE_GATEWAYS_GUIDE.md`, `config/node.manager.toml.example` and
`config/manager/`.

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
  token_file hot rotation/audit log/Prometheus metrics/HTTPS mTLS/CORS and
  archive backup proxy, hardened local UDS / remote mTLS gateway agent (log
  rotation, orphan cleanup, metrics, systemd supervision option), per-account
  actor serve with atomic risk reservations, bounded WS backpressure, option
  pricing/Greeks/IV with chain/analytics/surface endpoints, persisted transfer
  idempotency/limits and CTP bank-transfer bridge RPCs, archive DuckDB v3
  jobs/ticks with HTTPS/mTLS, Prometheus metrics, DuckDB export backups with
  retention + offline staged restore, single-writer guard and node-shared-MD
  tick source
- Web: existing SolidJS board adds the 管理 (admin) console page (status,
  shared MD, hosts/gateways/accounts, archive status/backup, audit, metrics)
  while `board/native` remains untouched; production build is served by the
  stdlib `tqsdk_web.py` proxy with HTTP/WebSocket forwarding
- Operational: `/healthz`, `/readyz`, `/metrics`, `/capabilities`, served OpenAPI `/openapi.json`/`/openapi.yaml`/`/docs`, admin CLI
  (`scripts/tqsdk_admin.py`), alert journal with dedup/silence/escalation/
  webhook retry, multi-account soak/reconcile/infra/acceptance tests, backup/
  retention/compaction/cert-renewal timers, ops disk/backup/cert metrics exporter, Prometheus scrape/rules examples, staged
  manager-only deploy with rollback, CI backend + web + fixture smoke
- CTP real-front integration and long-running soak are still external
  environment tests; run them against the real account before production.
  Native reverse gateway (NAT-initiated control/data transport) and per-account
  MD override remain unsupported; see `docs/REFACTOR_STATUS.md` for the
  complete status and explicit limitations.
