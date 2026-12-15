# Refactor status

## Completed

- C++ is isolated under `ctp/` and contains only the raw CTP bridge.
- Rust owns IPC, domain state, gateway orchestration, REST/WS, node runtime,
  catalog, archive and deployment tooling.
- CTP bridge links only CTP SDK + nlohmann-json; ABI version is `1` and is
  checked at startup. Bridge stop/destroy joins retry threads, detaches
  callbacks and releases APIs on shutdown.
- `tqsdk-ipc` uses single-buffer writes, connect/TLS handshake timeouts,
  no hidden command retries, longer command timeouts than gateway deadlines,
  real `verify_peer=false` TLS mode, optional client identity validation and
  `ResumeAck.md_reset_required` for incomplete replay detection.
- `tqsdk-tq` centralizes TQ WebSocket, protocol, normalization, proxy tunnels,
  cancellation-safe reader/writer tasks, bounded event channel and reusable
  history client across gateway and archive.
- Gateway hub replays market/trade frames with sequence continuity checks,
  publishes trade snapshots as sequenced hub events, detects incomplete replay
  and exposes descriptive reset signals. Session server has bounded inbound /
  outbound queues, per-session refcounted subscriptions with exact filtering,
  lazy command dedup cache (`4096` entries / 300s TTL), non-blocking service
  requests and heartbeat deadlines.
- Node runtime is manager-only: one shared market-data IPC runtime plus one
  TD-only IPC runtime per account, explicit handshake/resume/ready phases,
  desired-subscription union/reconciliation across accounts, sequence
  gap/duplicate/epoch tracking, reconnect/replay and graceful shutdown. The
  legacy combined connection runtime and `[ipc.*]` config were removed.
- Dynamic Host/Gateway/Account registry/admin API supports managed local/remote
  agents, external gateways, controller leases, rollback-safe changes, token
  file hot rotation, audit log, admin Prometheus metrics, admin HTTPS/mTLS,
  configurable CORS `allowed_origins` and an `/admin/archive/backup` proxy.
- `tqsdk-agent` supports UDS/mTLS control API, generated gateway configs,
  process/systemd supervision, restart/recovery, log rotation, stale orphan
  cleanup, token_file and Prometheus metrics.
- Archive adds Prometheus metrics, DuckDB `EXPORT DATABASE` backups
  (`backup_dir`, `backup_keep`, `/v1/backup` with retention pruning), staged
  offline restore (`restore` CLI with schema/row verification, `--force` and
  pre-restore DB backup), daemon single-writer pid guard and optional
  `tick.source="node"` shared-MD WebSocket consumption, plus HTTPS/mTLS.
- Option support includes Black-Scholes European and CRR American
  pricing/Greeks, bisection implied volatility, `/catalog/options/products`,
  `/catalog/option-chain/{underlying}`, `/option/analytics/{underlying}` and
  `/option/surface/{underlying}` with expiry/strike windows and quote merging.
- Live tooling includes `tqsdk_admin.py` CLI, idempotent provisioning script,
  multi-account soak/reconcile/read-only acceptance, manager smoke timer,
  manager-mode full-chain smoke, alert script with dedup/silence/escalation/
  webhook retries, cert status/rotation/SAN-preserving renewal and CSR signing,
  retention cleanup, daily archive backup and ops timers, Prometheus scrape/
  rules examples, plus the existing SolidJS web admin console served by
  `scripts/tqsdk_web.py` (HTTP + WebSocket proxy) without touching native.
- Domain state uses typed scalar/quote/order/position/account merge with
  lightweight `MarketDelta` (`QuoteChange`/`KlineChange`) and incremental kline
  hot path without full-state JSON round trips.
- Serve has per-account Actor routing, multi-account aggregate `/portfolio`,
  atomic risk reservations with commit/release and daily reset, typed task
  errors with COALESCEd event passes, global command ids, idempotent WS
  subscribe/unsubscribe and `view_width` propagation, writer task with bounded
  queue/byte backpressure, slow-consumer metrics and real JSON seq numbers.
- Serve exposes `/capabilities` and `/metrics` with real IPC/WS/queue/auth
  counters. Auth uses constant-time token comparison and explicit JSON body
  limits. Sensitive bank/transfer request models redact passwords and ID
  numbers in `Debug`.
- Transfer submission has per-account idempotency-key replay/conflict handling,
  in-flight serialization, configurable per-transfer/daily limits and real
  `daily_used` reporting; the sanitized transfer book persists atomically
  (`transfer_store`, `0600`) so replay/limits survive node restarts. Bank/CTP
  RPCs (`transfer.banks`/`registration`/`serial`/`bank_balance`/`submit`) are
  implemented in the C++ CTP bridge and proxied through the gateway account
  service; non-CTP adapters return explicit unsupported service errors.
- Catalog refresh serializes via a mutex, reuses one HTTP agent, validates all
  enabled sources before writing files atomically (`create_new` + `fsync` +
  rename) and swaps memory in one lock.
- Archive uses DuckDB schema v3 with unique indexes, migration dedupe, true
  transactional upsert for bars and series state, bounded CLI timeout/kill,
  private temp CSV files and atomic Parquet writes/compaction.
- Archive jobs use a typed `JobState`/`JobRecord`, persist `jobs.json` as
  `0600` via atomic temp+rename, wake retries immediately on cancellation via
  watch notification, classify transient history errors with bounded attempts,
  reuse TQ history connections, filter `skip_periods`/`refresh`, resume partial
  series from `earliest_ns`, and avoid loading every bar just to compute bounds.
- Tick collector uses generation-checked watch cancellation, flush/join on stop,
  auto-start when `tick.enabled`, safe partition paths for continuous symbols
  (`exchange_from_symbol`) and hive-pruned tick queries.
- Archive validates config before loading/starting, refuses non-loopback HTTP
  without a token, redacts token/proxy credentials in `Debug`, uses
  constant-time auth comparison and explicit body limits.
- Gateway/node/archive handle SIGTERM/SIGINT; gateway drains sessions and shuts
  down CTP bridges, archive stops and joins the tick collector, node gracefully
  stops HTTP/WS and all account actors.
- `scripts/deploy_backend.sh` and `deploy/systemd/*.service` provide staged
  deployment, backup, permission hardening, config preflight, restart, health
  verification and automatic rollback.
- CI installs DuckDB CLI, runs format/clippy/CTest/workspace tests/coverage,
  backend fixture manager smoke, Python alert/retention tests, and a web job
  running pnpm typecheck/unit tests/production build; the self-hosted soak
  workflow uses the manager-mode `ctp_session_soak.py --accounts` flow.

## Known intentional limitations

- Native reverse gateway transport (NATed agent initiating control/data
  connections) is not implemented; NATed hosts use mTLS over VPN/WireGuard or
  the SSH reverse-tunnel helper `scripts/reverse_ssh_tunnel.sh`.
- Per-account MD override is intentionally unsupported; all accounts share the
  single shared MD gateway.
- Dynamic account/gateway management is implemented through `/admin/*` and
  `scripts/tqsdk_admin.py`; the old public HTTP `POST /accounts` /
  `DELETE /accounts/{id}` routes remain unsupported (501) for compatibility.
- Legacy single-gateway combined node mode, `gw.toml`, `[ipc.*]` and
  `tqsdk-gw.service` were removed; rollback requires deployment backups/old git
  commit.
- Node kline/tick cache status endpoints report `enabled=false` because
  persistent cache ownership belongs to the archive/gateway; historical klines
  are proxied to the archive API.
- Non-CTP trading adapters reject account service RPCs explicitly; TQ TD does
  not implement settlement/transfer services. CTP bank-transfer RPCs require a
  real CTP TD front and have only been exercised through local unit/build
  checks, not a live bank transfer.
- Certificate tooling uses a local CA with CSR signing and automatic leaf
  renewal; a built-in ACME client is not provided (external CA certificates can
  be enrolled through the CSR flow).
- Offline tests cover manager/split topology, admin security/CORS, agent
  hardening, remote mTLS, options, transfer persistence, archive backups/
  restore/metrics/node tick feed, ops scripts and web unit tests; real CTP
  front/account connectivity, bank transfer and long-running broker soaks
  remain external environment checks (currently running against SimNow).

## Operational notes

- Deployment configs must stay `0600` in `0700` directories; rotate any
  credential ever written to logs/journals and remove old root-owned journal
  copies with administrator privileges.
- Deployment layout default: `/home/hnlcf/Applications/tqsdk` with `bin/`,
  `lib/`, `config/`, `run/`, `archive/`, `logs/`, `systemd/`.
