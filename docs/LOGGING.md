# Logging

The Rust backend uses `tracing` with module targets.

## Defaults

- `tqsdk-gw` defaults to:
  `info,tqsdk_gateway=debug,tqsdk_tq=debug,tqsdk_ipc=debug`
- `tqsdk-node` defaults to:
  `info,tqsdk_node=debug,tqsdk_serve=debug,tqsdk_catalog=debug,tqsdk_ipc=debug`
- `tqsdk-archived` defaults to:
  `info,tqsdk_archive=debug,tower_http=info`

Override with `RUST_LOG`:

```bash
RUST_LOG=tqsdk_agent=trace,tqsdk_gateway=trace ./dist/backend/bin/tqsdk-agent -c config/agent.toml
RUST_LOG=tqsdk_node=trace,tqsdk_serve=trace ./dist/backend/bin/tqsdk-node -c config/node.toml
RUST_LOG=tqsdk_archive=trace,tower_http=info ./dist/backend/bin/tqsdk-archived -c config/archive.toml
# Managed gateway child logs (rotated):
tail -f run/agent/logs/md-tq.log
```

## Key events

Gateway:

- adapter selection and IPC transport/TLS mode
- TCP/UDS listen address and graceful shutdown signal
- node hello/handshake, subscription and command/service requests
- IPC session disconnect and heartbeat timeout
- CTP bridge start/stop and upstream reconnect

Node:

- config summary, account count and primary account
- account actor startup and graceful shutdown
- IPC connect/reconnect/resume and subscription reconciliation
- sequence gap/duplicate/epoch diagnostics and reported IPC metrics
- HTTP request method/path/status/latency
- WebSocket client lifecycle and slow-consumer drops

Archive:

- validated configuration, DuckDB schema/version initialization
- HTTP bind/token requirement
- typed job state transitions, retries, cancellation and resume
- tick collector generation start/connect/flush/stop/exit
- persistent history connection retries and compaction results

## Observability endpoints

- Node `GET /healthz`: liveness, package version.
- Node `GET /readyz`: readiness (`md.ready` + `td.ready`) / account-selected via `?account=`.
- Node `GET /metrics`: JSON IPC frame/dup/gap/epoch counters, WS client/queue
  peaks/drops/auth counters, tick fanout and readiness.
- Node `GET /capabilities`: explicit supported/proxied/unsupported matrix.
- Admin `GET /admin/status`, `GET /admin/audit`, `GET /admin/metrics`
  (Prometheus: manager/md/accounts/gateways/hosts).
- Agent `GET /metrics` (Prometheus, token required): gateway states/restarts.
- Archive `GET /healthz`, `GET /v1/status`, `GET /metrics` (Prometheus).
- Alerts: `logs/alerts.jsonl` + optional webhook; systemd `OnFailure` records
  unit failures.

## Security

Do not log:

- passwords, auth codes or tokens
- full gateway/TQ URLs containing credentials
- bank passwords or ID-card numbers

CTP order logs include rid/instrument/volume, but not account password.
HTTP request logging records method/path/status/latency only and never dumps
request bodies (which may include `bank_password`).

Rust configuration and request `Debug` implementations redact secrets
(`<redacted>`) and tests assert this for node `ServeFile`/`AuthFile`,
gateway CTP/TQ configs, serve `ServeSettings`/`TransferRequest`/
`BankBalanceRequest`, and archive `ArchiveSection`/`HttpSection`/`TqSection`.
If a new struct can hold credentials or proxy userinfo, implement `Debug`
explicitly rather than deriving it.

Deployment config files containing passwords/tokens must be mode `0600`
(config directories `0700`). `scripts/deploy_backend.sh` enforces these modes
and seeds missing configs from non-secret examples with `0600`. If a credential
was ever written to logs or journals, rotate it at the source and purge the
exposed log copies (old root-owned journal archives need administrator help).
