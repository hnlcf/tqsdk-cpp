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
- Node runtime has explicit handshake/resume/ready phases, cancellation-safe
  reader task, desired-subscription buffering and delta reconciliation,
  idempotent subscription state, sequence gap/duplicate/epoch tracking, IPC
  stats reporting to serve metrics, reconnect backoff and graceful SIGTERM/SIGINT
  shutdown.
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
  `daily_used` reporting; bank/CTP RPCs are proxied to the gateway account
  service and non-CTP adapters return explicit unsupported service errors.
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
- CI installs DuckDB CLI, runs format/clippy/CTest/workspace tests/coverage;
  the GitHub-hosted workflow is green.

## Known intentional limitations

- `GET /option/analytics/{underlying}` and
  `GET /option/surface/{underlying}` return HTTP 501 with explicit errors.
- Dynamic account creation/deletion is not implemented (`POST /accounts` and
  `DELETE /accounts/{id}` return 501); accounts are static `node.toml
  [[accounts]]` entries.
- Node kline/tick cache status endpoints report `enabled=false` because
  persistent cache ownership belongs to the archive/gateway; historical klines
  are proxied to the archive API.
- Non-CTP trading adapters reject account service RPCs explicitly; TQ TD does
  not implement settlement/transfer services. Transfer idempotency and limits
  are process-local (reset on node restart).
- Offline backend tests cover mock/mTLS/two-gateway boundaries; real CTP
  front/account connectivity and long-running broker soaks remain external
  environment checks.

## Operational notes

- Deployment configs must stay `0600` in `0700` directories; rotate any
  credential ever written to logs/journals and remove old root-owned journal
  copies with administrator privileges.
- Deployment layout default: `/home/hnlcf/Applications/tqsdk` with `bin/`,
  `lib/`, `config/`, `run/`, `archive/`, `logs/`, `systemd/`.
