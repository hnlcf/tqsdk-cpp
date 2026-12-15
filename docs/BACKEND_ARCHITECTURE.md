# Backend architecture: gateway, node, archive

This document describes the **current Rust backend**, not the historical C++
implementation. The C++ tree is only the CTP bridge under `ctp/`.

## 1. Process topology

```text
                    +----------------------+
                    | TQ MD / TQ TD        |
                    | CTP MD / CTP TD      |
                    | Sim TD / Mock MD     |
                    +----------+-----------+
                               |
                               v
                    +----------------------+
                    | tqsdk-gw             |
                    | gateway process      |
                    |                      |
                    | MD/TD adapters       |
                    | Hub + replay         |
                    | IPC server           |
                    +----------+-----------+
                               |
                     IPC: TCP/UDS + TLS
                     JSON or MessagePack
                     seq / epoch / resume
                               |
              +----------------+----------------+
              |                                 |
              v                                 v
    +----------------------+          +----------------------+
    | tqsdk-node           |          | tqsdk-archived       |
    | API/data process     |          | archive process      |
    |                      |          |                      |
    | one Actor per account|          | DuckDB               |
    | Catalog downloader   |          | Parquet ticks        |
    | REST + WebSocket     |          | TQ history/collector |
    | multi-account router |          | HTTP archive API     |
    +----------+-----------+          +----------+-----------+
               |                                 |
               v                                 v
         Board / REST / WS                  archive clients
```

### Process boundaries

- `gw` never opens the archive database.
- `node` never opens the archive DuckDB directly.
- `archive` is the only DuckDB writer.
- `ctp/` is a shared library loaded by `gw`, not its own process.
- `tqsdk-tq` is a shared Rust library crate used by gateway MD/TD and archive
  history/tick services, so TQ WebSocket framing, proxy handling, protocol
  parsing and normalization cannot drift between processes.
- Rust dependencies are explicit and pinned; IPC wire layout is frozen.

## 2. Gateway (`tqsdk-gw`)

Responsibilities:

- Connect to upstream market-data and trading adapters.
- Normalize upstream events into `MarketDataPatch` / `TradePatch`.
- Maintain minimal gateway state needed for snapshots and replay.
- Own the IPC server and per-session handshake.
- Assign a gateway epoch and monotonic market/trade sequence numbers.
- Keep a bounded replay window (4096 frames).
- Forward subscribe/release commands and service requests to adapters.

Supported adapter modes:

```text
md.kind = mock | tq | ctp | none
td.kind = sim | tq | ctp | none
```

IPC:

```text
[length:u32be][type:u8][encoding:u8][payload]
length = payload + 2
encoding: json=0, msgpack=1
```

Gateway sends:

- `HelloAck`
- `MarketDataPush`
- `TradePush`
- `TradeSnapshot`
- `CommandAck`
- `ServiceResponse`
- heartbeat frames

Gateway receives:

- `Hello`
- `Subscribe`
- `Command`
- `ServiceRequest`
- `Resume`
- heartbeat frames

Gateway session behavior:

- Bounded outbound queue per session (`OUTBOUND_QUEUE`) with a dedicated writer
  task; async adapter commands/services never block heartbeat handling.
- Session subscriptions are reference counted per session and filtered exactly
  before forwarding (`quotes` / `klines` only for subscribed keys).
- Commands are deduplicated by `rid` with a bounded TTL cache (4096 entries,
  300s); multiple snapshot waiters coalesce into one adapter request.
- Hub replay detects incomplete replay and sets `ResumeAck.md_reset_required`
  (market) / `td_snapshot_required` (trading) so nodes perform a full resync.
- Graceful SIGTERM/SIGINT stops accepting sessions, drains active sessions with
  a bounded timeout and closes CTP bridges through the adapter command channel.

Important boundary:

- Gateway does not know about HTTP/WS clients.
- Gateway does not download or own `symbol.json`.
- Gateway does not write archive data.

## 3. Node (`tqsdk-node`)

Responsibilities:

- Read `node.toml` and resolve all configured accounts.
- For every `[[accounts]]` entry:
  - create one `IpcHandle`
  - create one `ActorHandle`
  - connect to that account's gateway IPC group
- Build a primary router that maps account id to Actor.
- Route HTTP/WS `?account=` to the selected account Actor.
- Default to `primary_account` when no account is supplied.
- Reject unknown accounts with 404.
- Maintain per-account:
  - market state
  - trading state
  - risk state
  - task/algo state
  - WS subscribers
- Serve REST and WebSocket.
- Run an explicit IPC state machine (`Handshaking` → `Resuming` → `Ready`) with
  handshake/heartbeat deadlines, cancellation-safe reader task, buffered
  desired subscriptions reconciled as minimal release/add deltas, idempotent
  quote/kline pinning, sequence gap/duplicate/epoch tracking and backoff
  reconnect.
- Report IPC continuity counters to serve metrics and shut down HTTP/WS plus
  all account actors gracefully on SIGTERM/SIGINT.

### Node data path

```text
gateway IPC
   |
   v
node run_ipc(account)
   |
   +--> MarketDataPush -> MarketDataPatch -> account Actor
   +--> TradePush      -> TradePatch      -> account Actor
   +--> TradeSnapshot  -> TradePatch      -> account Actor
   |
   v
account Actor state
   |
   +--> REST reads
   +--> WS snapshots/deltas
```

### Catalog path

`tqsdk-catalog` is owned by `node`:

```text
remote symbol.json ───────┐
remote continuous table ──┼--> validate -> atomic file -> in-memory catalog
remote holiday calendar ──┘
```

Catalog is not fetched by `gw`, because gateway adapters only need symbol
strings sent by node subscriptions.

Catalog-backed node endpoints:

```text
/catalog/status
/catalog/instruments
/catalog/instruments/{id}
/catalog/options/products
/catalog/option-chain/{underlying}
/holiday/status
```

### Node does not own DuckDB

The node does not open `archive.duckdb`. Historical `/kline?before=...`
requests are proxied synchronously to the archive HTTP API
(`/v1/klines?before_ns=...`), using `serve.archive_url` (default
`http://127.0.0.1:18093`) and optional `serve.archive_token`. The node still
serves live/no-`before` klines from its in-memory market state.

## 4. Archive (`tqsdk-archived`)

Responsibilities:

- Be the single DuckDB writer.
- Maintain K-line tables and series coverage state using schema v3:
  unique indexes, migration dedupe, transactional staging upsert for bars and
  delete+insert upsert for series state, bounded DuckDB CLI timeout/kill and
  private `0600` temp CSV files.
- Maintain tick data as partitioned Parquet under
  `exchange=<exchange>/year=<YYYY>/month=<MM>` using shared symbol exchange
  extraction (including continuous contracts), atomic Parquet temp+rename and
  atomic compaction that writes the replacement before deleting old files.
- Run history backfill/update jobs against TQ with reusable per-series history
  connections, transient-error retry classification, bounded retries, numeric
  proxy rotation, cancellation-aware waits, partial-series resume from
  `earliest_ns`, and series bounds computed by aggregate SQL instead of loading
  every bar into memory.
- Persist typed job records to `archive.jobs_file` (`0600`, unique temp +
  fsync + rename), mark queued/running jobs `interrupted` on restart, emit
  progress, and wake cancellation immediately via watch notification.
- Run the tick collector against TQ with generation-checked watch shutdown,
  cancellable connect/idle waits, final buffer flush + task join, and
  auto-start when `archive.tick.enabled`.
- Validate config before loading/starting, enforce constant-time HTTP token
  comparison, explicit body limits and non-loopback token requirement.
- Expose archive HTTP endpoints and graceful SIGTERM/SIGINT handling.
- Read catalog `symbol.json` for universe resolution; it does not download it.

### Archive data path

```text
TQ history websocket ----------> archive history jobs
TQ market websocket -----------> archive tick collector
                                      |
                                      v
                              DuckDB + Parquet
                                      |
                                      v
                              archive HTTP API
```

Current archive endpoints include:

```text
/healthz
/v1/status
/v1/klines
/v1/coverage
/v1/ticks
/v1/ticks/ingest
/v1/jobs
/v1/jobs/{id}
/v1/jobs/{id}/cancel
/v1/services/tick
/v1/services/tick/start
/v1/services/tick/stop
```

### Archive data ownership

- DuckDB: `archive/archive.duckdb` by default.
- Tick Parquet: `archive/ticks/` by default.
- Catalog symbols: `run/symbol.json` by default after node catalog refresh.
- Archive fallback: if `archive.symbols_file` is missing, it tries
  `run/symbol.json`.

## 5. Catalog / archive interaction

Preferred deployment:

```text
node starts
  -> catalog downloads symbol.json
  -> writes run/symbol.json
archive starts
  -> reads archive.symbols_file
  -> or run/symbol.json
```

This means the node must have completed at least one catalog refresh before
archive resolves an `all`/`priority` universe. If archive starts first, its
symbol universe is unavailable until the next restart or until the file is
provided externally.

## 6. Multi-account routing

```text
HTTP /stream?account=account-b
             |
             v
      account route middleware
             |
             v
      primary Actor router
             |
             +--> account-a Actor -> IPC gw-a
             +--> account-b Actor -> IPC gw-b
```

Rules:

- No `account` -> primary account.
- Known account -> its Actor/IPC/TradingService/TaskManager.
- Unknown account -> HTTP 404.
- WebSocket upgrade selects the Actor before handing off the socket; task-local
  request state is not relied on after the HTTP response returns.
- Orders are issued with process-unique ids because the gateway deduplicates
  commands by `rid`, including across per-account task managers.

## 7. Failure boundaries

- Gateway IPC disconnect:
  - node marks that account disconnected
  - pending commands/services fail
  - reconnect uses backoff, resumes the last epoch/sequence, and resubscribes
    all desired symbols/klines
- TQ MD/TD disconnect:
  - adapters reconnect with the saved subscriptions/state
  - CTP snapshots and TQ TD snapshots return promptly instead of blocking
    gateway IPC heartbeats
- Catalog download failure:
  - old file and old in-memory snapshot remain
  - node catalog endpoints remain available with old data
  - error is exposed in `/catalog/status`
- Archive unavailable:
  - archive data is independent of live node state
  - node live market/trading state continues

## 8. Configuration ownership

| File | Owner | Purpose |
|---|---|---|
| `config/node.toml` | node | manager registry, admin security, serve, catalog; deployment-local `0600` |
| `config/agent.toml` | gateway agent | UDS/mTLS control endpoint, token file, managed gateways; deployment-local `0600` |
| `config/archive.toml` | archive | DuckDB, ticks, TQ history, HTTP/HTTPS, backups; deployment-local `0600` |
| `config/shared/cache.toml` | node include | catalog sources |
| `config/manager/*.json` | admin CLI/API | gateway/account/host request templates |

Gateway configs are generated by `tqsdk-agent` under its private
`state_dir/gateways/`; there is no static `gw.toml` or node `[ipc.*]`
configuration. Local deployment configs and token files must never be
committed.

## 9. Deployment, permissions, health and rollback

Preferred deployment flow:

```bash
./scripts/build_backend.sh --release --test
./scripts/deploy_backend.sh --dry-run
./scripts/deploy_backend.sh --install-units
```

`scripts/deploy_backend.sh`:

1. Validates source binaries/libs and runs `--check-config` preflight on staged
   node/agent binaries.
2. Seeds missing manager configs from non-secret examples only, never overwrites
   existing deployment configs; enforces `0600` files and `0700` dirs.
3. Copies current `bin/` and `lib/` to `.backups/<timestamp>/`.
4. Swaps staged binaries and libraries, optionally installs rendered manager
   and live-test templates from `deploy/systemd/` and reloads user systemd.
5. Restarts `tqsdk-agent.service`, `tqsdk-node.service`, `tqsdk-archived.service`
   (overridable via `TQSDK_UNITS`), verifies node/archive `/healthz`, optional
   `/readyz`, and agent unit active.
6. Restores previous `bin/`/`lib/`, restarts services and retries health when
   verification fails (automatic rollback).

Serve exposes `GET /capabilities` as the machine-readable capability matrix and
`GET /metrics` with real IPC continuity, WS queue/peak/drop/slow-close, auth
and readiness counters. Token comparisons use constant-time byte comparison.

## 10. Current intentional limitations

- Bank-transfer RPCs (`transfer.banks`, `transfer.registration`,
  `transfer.serial`, `transfer.bank_balance`, `transfer.submit`) are implemented
  in the C++ CTP bridge and forwarded through the gateway account service; only
  CTP TD adapters support them, and live bank-transfer execution depends on the
  broker front and has not been exercised against real bank connectivity.
- Non-CTP trading adapters reject service RPCs with
  `service '...' is not supported`; TQ TD does not implement settlement or
  transfer services.
- Legacy HTTP `POST /accounts` / `DELETE /accounts/{id}` routes remain
  unsupported (HTTP 501); dynamic account/gateway management is exposed on the
  admin API under `/admin/*` (CLI `scripts/tqsdk_admin.py`, web 管理 console);
  see `docs/REMOTE_GATEWAYS_GUIDE.md`. kline/tick cache status endpoints report
  `enabled=false` because persistent cache ownership is in the archive/gateway,
  not the node.
- Option analytics/surface are implemented for European Black-Scholes and
  American CRR models with bisection IV; exotic models, dividends schedules
  beyond a continuous yield, and volatility calibration are not provided.
- Transfer submission is idempotent per account with persisted sanitized
  replay/limit state (`serve.transfer_store`, atomic `0600`) and configurable
  per-transfer/daily limits (`TQSDK_TRANSFER_MAX_AMOUNT`,
  `TQSDK_TRANSFER_DAILY_LIMIT`).
- Historical `/kline/{symbol}/{duration_ns}?before=...` is proxied to the
  archive API; live/no-`before` klines remain in node memory. There is no
  separate node-side historical cache.
- No native node-initiated reverse gateway transport for NATed agents;
  use mTLS over WireGuard/VPN or `scripts/reverse_ssh_tunnel.sh`. Per-account MD
  override is intentionally unsupported (one shared MD gateway).
- Real CTP front/account and multi-gateway broker soak tests are external
  environment tests; local mock two-gateway, mTLS, option, transfer and restore
  tests cover the routing/transport boundaries.

## 11. Remote gateways, dynamic accounts and operations

The backend is manager-mode only: one node owns a shared market-data link and
each trading account has an independent TD gateway. Local and remote gateways
are managed through a unified Host/Gateway/Account registry and `tqsdk-agent`
processes (UDS locally, mTLS HTTPS remotely). Dynamic add/update/remove is
exposed on the node admin API (loopback or admin HTTPS/mTLS) with token file
rotation, audit log, Prometheus metrics, configurable CORS origins and an
archive backup proxy; the SolidJS web 管理 page talks to the same admin API via
the same-origin `/admin-api` proxy in `scripts/tqsdk_web.py`. CTP credentials
are persisted only by the gateway agent (`0600`), TD gateways enforce a
single-controller lease, and archive remains an independent DuckDB/HTTP(S) data
plane with metrics, DuckDB export backups (retention + staged offline restore),
single-writer pid guard and optional node shared-MD tick feed. Operational
helpers include cert CSR/signing/rotation/status, alert dedup/silence/
escalation/webhook retry, log/backup retention timers, Prometheus scrape/rules
examples and CI backend/web/fixture smoke. Full configuration, API, CLI, alerts
and test details are in `docs/REMOTE_GATEWAYS_GUIDE.md` and
`docs/REMOTE_GATEWAYS.md`.
