# Logging

The Rust backend uses `tracing` with module targets.

## Defaults

- `tqsdk-gw` defaults to:
  `info,tqsdk_gateway=debug,tqsdk_tq=debug,tqsdk_ipc=debug`
- `tqsdk-node` defaults to:
  `info,tqsdk_node=debug,tqsdk_serve=debug,tqsdk_catalog=debug,tqsdk_ipc=debug`
- `tqsdk-archived` defaults to:
  `info,tqsdk_archive=debug,tower_http=info`
- `tqsdk-web` (stdlib web console/proxy) logs access/proxy lines to journald and
  serves `/healthz`; use `journalctl --user -u tqsdk-web.service -f`.
- Admin audit JSONL (`run/admin_audit.jsonl`) and alerts JSONL (`logs/alerts.jsonl`)
  are separate machine-readable logs with `0600` permissions.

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
- admin mutations, archive backup proxy, transfer idempotency/limit rejections
  (secrets and transfer values sanitized)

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
  (Prometheus: manager/md/accounts/gateways/hosts), `POST /admin/archive/backup`
  (archive backup proxy with `?keep=`), CORS via `admin.allowed_origins`.
- Agent `GET /metrics` (Prometheus, token required): gateway states/restarts.
- Archive `GET /healthz`, `GET /v1/status`, `GET /metrics` (Prometheus).
- Web console/proxy `GET http://127.0.0.1:18085/healthz`; same-origin `/api/*`
  (including `/api/stream` WebSocket) and `/admin-api/*`.
- Prometheus scrape/rules examples: `deploy/prometheus/tqsdk-scrape.example.yml`
  and `tqsdk-alerts.rules.yml` (deployed under `<install>/prometheus/`).
- Alerts: `logs/alerts.jsonl` + `logs/alert_state.json` + `logs/alert_silences.json`;
  `scripts/tqsdk_alert.py` supports dedup window (`TQSDK_ALERT_DEDUP_WINDOW`,
  default 300s), critical escalation after repeat threshold
  (`TQSDK_ALERT_ESCALATE_AFTER`, default 3), temporary silences
  (`--action silence --source ... --match ... --silence-minutes ...`), recovery
  state clearing, and webhook retries with optional Bearer token
  (`TQSDK_ALERT_WEBHOOK_URL`, `TQSDK_ALERT_WEBHOOK_TOKEN`,
  `TQSDK_ALERT_WEBHOOK_RETRIES`). Systemd `OnFailure` records unit failures.
- Infra monitor snapshots (`logs/live_infra/infra_<date>.jsonl`) include
  `certificates` and `disk` (`percent`, `logs_mb`) alongside readyz/metrics/
  archive/tick/agent/smoke; cert status comes from `scripts/tqsdk_cert_status.py`
  and expiry alerts feed the same dedup/escalation pipeline.
- Retention: `scripts/tqsdk_retention.py` prunes old live test logs/smoke reports,
  rotates/prunes archive logs by size/age, and prunes old archive backups beyond
  `backup_keep`; scheduled by `tqsdk-retention.timer`. Certificates renew via
  `scripts/rotate_mtls_certs.sh` / `tqsdk-cert-rotate.timer`; archive backups
  run via `tqsdk-archive-backup.timer` (DuckDB export + `backup_keep`).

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

The persisted transfer book (`serve.transfer_store`) only stores sanitized
fields (fingerprint/idempotency metadata; never bank passwords or ID numbers)
and is written atomically with `0600`. Alert webhook token and admin/agent
tokens are read from environment/token files and never logged or included in
web console responses.
