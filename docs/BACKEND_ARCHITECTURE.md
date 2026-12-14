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
- Maintain K-line tables and series coverage state.
- Maintain tick data as partitioned Parquet.
- Run history backfill/update jobs against TQ, with persisted job state
  (`archive.jobs_file`), progress, restart `interrupted` marking, and resume
  filtering by completed series (`series_state.history_complete`).
- Run the tick collector against TQ.
- Expose archive HTTP endpoints.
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
| `config/gw.toml` | gateway | upstream adapters + IPC server |
| `config/node.toml` | node | accounts, IPC clients, serve, catalog |
| `config/archive.toml` | archive | DuckDB, ticks, TQ history, HTTP |
| `config/shared/cache.toml` | node include | catalog sources |
| `config/shared/tq*.toml` | gateway/archive | TQ endpoints |

Local secrets and deployment-specific files (`config/archive.toml`,
`config/node.toml`, `scripts/run_live.sh`) must never be committed.

## 9. Current intentional limitations

- CTP settlement `settlement.query` / `settlement.confirm` /
  `settlement.confirm_status` RPCs are implemented; bank-transfer RPCs
  (`transfer.*`) are not implemented and return an explicit service error
  (HTTP 502 through the node).
- Non-CTP trading adapters reject service RPCs with
  `service '...' is not supported`; TQ TD does not implement settlement or
  transfer services.
- `GET /option/analytics/{underlying}` and `GET /option/surface/{underlying}`
  return HTTP 501; `POST /accounts` and `DELETE /accounts/{id}` return HTTP 501
  because accounts are static in `node.toml [[accounts]]`; kline/tick cache
  status endpoints report disabled.
- Historical `/kline/{symbol}/{duration_ns}?before=...` is proxied to the
  archive API; live/no-`before` klines remain in node memory. There is no
  separate node-side historical cache.
- Real CTP front/account and multi-gateway broker soak tests are external
  environment tests; local mock two-gateway and mTLS tests cover the routing
  and transport boundaries.
