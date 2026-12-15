# Remote Gateways, Dynamic Accounts and Archive Positioning

This document describes the split MD/TD topology, cross-machine gateway
management and the archive data-plane boundary added to the Rust backend.
For a Chinese deployment/operations guide, config file set and local
multi-gateway bring-up procedure, see `docs/REMOTE_GATEWAYS_GUIDE.md`.

## 1. Topology

```text
                    admin client (local loopback / SSH tunnel)
                                   │
                                   ▼
┌──────────────────────────────────────────────────────────────┐
│ tqsdk-node                                                   │
│  Admin API (/admin/*) + data HTTP/WS (/quote, /order, ...)   │
│  Registry (run/registry.json, 0600)                          │
│  Shared MarketCore ── one MD IPC/TLS link                    │
│  Trading runtimes ─── one TD IPC/TLS link per account        │
└──────────┬───────────────────────────────────┬───────────────┘
           │ local UDS or remote mTLS          │ HTTP(S) + token
           ▼                                   ▼
   tqsdk-agent (local/remote)             tqsdk-archived
     └─ manages tqsdk-gw processes           (independent DuckDB
        (MD-only or TD-only gateways)         data plane)
```

One node supports:

- one shared market-data gateway (`md` role: TQ or CTP)
- multiple trading gateways (`td` role), each bound to at most one account
- local and remote gateway hosts registered in the same registry
- manager mode is mandatory; the legacy combined MD+TD node runtime and
  `[ipc.*]`/`gw.toml` configuration were removed

## 2. Resource model

- **Host**: a gateway agent endpoint.
  - `socket`: local UDS agent path
  - `url`: remote agent base URL (`https://...` requires `agent_tls`)
  - `token`: agent bearer token (never returned by admin GET)
  - `agent_tls`: client TLS config for HTTPS agent control
  - `gateway_tls`: client TLS config used for TCP+TLS data links to gateways
    managed on that host
- **Gateway**: `id`, `role` (`md` / `td` / `both`), `ownership`:
  - `managed`: created through an agent; node sends the desired
    `ManagedGatewaySpec`, agent persists it and supervises the child process
  - `external`: process lifecycle is external; node only stores endpoint and
    TLS client config and attaches IPC
- **Account**: node logical account `id` bound to one `td_gateway`; optional
  `label`; shared MD gateway is selected with `[manager].shared_md_gateway`
  (or `PUT /admin/market-data`).

The node never persists CTP passwords/auth codes for managed gateways. The
agent persists the full spec and generated gateway config under its private
`state_dir` (`0700` dirs, `0600` files). `state.json` is the agent's durable
desired state and is restored on agent restart.

## 3. Node configuration

Manager-mode configuration example:

```toml
primary_account = "ctp-a"

[manager]
enabled = true
registry_file = "run/registry.json"
controller_id = "node-main"
shared_md_gateway = "md-main"

[admin]
enabled = true
bind = "127.0.0.1"       # non-loopback requires admin.tls + require_client_cert=true
port = 18084
token_file = "run/admin.token"   # re-read per request (hot rotation); or token = "..."
audit_log = "run/admin_audit.jsonl"
# [admin.tls] ca_file/cert_file/key_file/server_name + require_client_cert = true

[serve]
bind = "127.0.0.1"
port = 18081
symbols = ["SHFE.rb2701"]

[[hosts]]
id = "local"
socket = "run/agent.sock"
token = "replace-with-agent-token"
# gateway_tls = { ... }  # needed when agent-managed gateways advertise tcp+TLS endpoints

[[hosts]]
id = "remote-a"
url = "https://10.0.0.12:18443"
token = "replace-with-agent-token"
[hosts.agent_tls]
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/node.pem"
key_file = "config/tls/node.key"
server_name = "agent-a.internal"
verify_peer = true
[hosts.gateway_tls]
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/node.pem"
key_file = "config/tls/node.key"
server_name = "gateway-a.internal"
verify_peer = true

# External gateways are declared directly; managed gateways are created via
# the admin API and persisted in registry_file.
[[gateways]]
id = "md-main"
role = "md"
ownership = "external"
endpoint = "tcp://127.0.0.1:14330"
[gateways.tls]
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/node.pem"
key_file = "config/tls/node.key"
server_name = "localhost"
verify_peer = true

[[accounts]]
id = "ctp-a"
td_gateway = "ctp-b-td"
label = "CTP A"
```

Notes:

- `[manager].controller_id` is sent in IPC Hello frames and should be stable;
  trading gateways enforce single-controller identity/lease.
- Every `[[accounts]]` entry must have `td_gateway`; legacy `ipc` accounts and
  `[manager].enabled=false` are rejected.
- Non-loopback gateway endpoints must use TLS; non-loopback agent binds require
  TLS and client certificates.

## 4. Agent configuration

`tqsdk-agent` listens on a `0600` UDS socket (local) or mTLS TCP endpoint
(remote). See `config/agent.toml.example`:

```toml
[agent]
id = "remote-a"
bind = "0.0.0.0:18443"
token = "replace-with-agent-token"
state_dir = "run/agent"
gateway_bin = "bin/tqsdk-gw"
restart_delay_ms = 1000
token_file = "run/agent.token"    # optional hot-rotated token file
log_max_bytes = 10485760
log_keep_files = 3
supervision = "process"           # or "systemd" (systemd-run --user units)

[agent.tls]
enabled = true
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/agent.pem"
key_file = "config/tls/agent.key"
server_name = "agent-a.internal"
verify_peer = true
require_client_cert = true
```

Agent HTTP API (all routes except `/healthz` require `x-tqsdk-agent-token` or
`Authorization: Bearer <token>`, plus mTLS when configured):

- `GET /healthz`
- `GET /metrics` (Prometheus: uptime/gateways/gateway state/restarts)
- `GET /v1/info`
- `GET /v1/gateways`
- `GET /v1/gateways/{id}`
- `PUT /v1/gateways/{id}` body: `ManagedGatewaySpec`
- `POST /v1/gateways/{id}/restart`
- `DELETE /v1/gateways/{id}`

The agent writes gateway config (`gateways/<id>.toml`, `0600`), rotating process
logs (`logs/<id>.log`, `0600`), PID/socket files (`run/`, `0600`), CTP flow
directories (`flows/`, `0700`), and supervises the gateway child with restart
backoff. On startup it terminates stale gateway processes whose cmdline still
matches a managed config, then recovers desired state. `supervision="systemd"`
uses transient `systemd-run --user --unit=tqsdk-gw-<id>` units instead of direct
child processes. Deleting a gateway stops the child and removes its config.
Process output never includes CTP credentials in API responses or status
objects.

## 5. Node admin API

All routes except `/healthz` require `x-tqsdk-admin-token` or
`Authorization: Bearer <token>`. `admin.token_file` is re-read on every request
for hot rotation; `audit_log` records redacted method/path/status/auth entries
(also exposed at `GET /admin/audit`). `GET /admin/metrics` exposes Prometheus
metrics. Non-loopback admin binds require `[admin.tls]` with
`require_client_cert=true`. `scripts/tqsdk_admin.py` wraps this API and reads
node config directly.

The admin API listens on a separate loopback port (`[admin]`) and requires
`x-tqsdk-admin-token` or `Authorization: Bearer <admin-token>` on all routes
except `/healthz`.

- `GET /admin/status`
- `GET /admin/hosts`, `POST /admin/hosts`, `DELETE /admin/hosts/{id}`
- `GET /admin/gateways`, `POST /admin/gateways`, `GET /admin/gateways/{id}`,
  `PUT /admin/gateways/{id}`, `DELETE /admin/gateways/{id}?force=true`,
  `POST /admin/gateways/{id}/restart`
- `GET /admin/accounts`, `POST /admin/accounts`,
  `DELETE /admin/accounts/{id}?force=true`
- `PUT /admin/market-data` body `{"gateway":"md-main"}`
- `GET /admin/archive/status`

Managed gateway creation:

```json
POST /admin/gateways
{
  "mode": "managed",
  "host": "remote-a",
  "spec": {
    "id": "ctp-a-td",
    "role": "td",
    "td_kind": "ctp",
    "ctp": {
      "md_front": "tcp://...",
      "td_front": "tcp://...",
      "broker_id": "9999",
      "user_id": "123456",
      "password": "...",
      "auth_code": "...",
      "app_id": "..."
    },
    "ipc": {
      "transport": "tcp",
      "tcp_host": "0.0.0.0",
      "tcp_port": 15330,
      "advertise_host": "10.0.0.12",
      "tls": {
        "enabled": true,
        "ca_file": "/etc/tqsdk/tls/ca.pem",
        "cert_file": "/etc/tqsdk/tls/gw.pem",
        "key_file": "/etc/tqsdk/tls/gw.key",
        "server_name": "gateway-a.internal",
        "require_client_cert": true
      }
    }
  }
}
```

If `spec.controller_id` is omitted for a TD gateway, node fills it with its
own `controller_id`. CTP credentials are forwarded to the agent over mTLS/UDS
and are not stored in node's registry.

Account creation can bind an existing gateway or atomically create an embedded
external/managed gateway:

```json
POST /admin/accounts
{
  "id": "ctp-a",
  "td_gateway": "ctp-a-td",
  "label": "CTP A",
  "gateway": {
    "mode": "external",
    "id": "ctp-a-td",
    "role": "td",
    "endpoint": "tcp://10.0.0.12:15330",
    "data_tls": {
      "ca_file": "config/tls/ca.pem",
      "cert_file": "config/tls/node.pem",
      "key_file": "config/tls/node.key",
      "server_name": "gateway-a.internal"
    }
  }
}
```

Deletion rules:

- `DELETE /admin/gateways/{id}` fails if any account references the gateway;
  a shared MD gateway additionally requires `force=true`.
- `DELETE /admin/accounts/{id}` rejects accounts with open orders or positions
  unless `force=true`; removing the primary account promotes the next account.
- Embedded newly-created gateways are rolled back if account creation fails.

## 6. IPC identity, capability and lease rules

- Gateway `[gateway] id` advertises `gateway_id` in Hello/HelloAck; node
  validates the expected id.
- Node sends `controller_id`, `md_present`, `td_present`; gateway advertises
  its MD/TD capability and rejects mismatched roles (e.g. subscribing on a
  TD-only gateway).
- A TD gateway admits one active controller lease. Reconnecting with the same
  controller id succeeds; a different controller id is rejected. MD-only
  gateways do not take a controller lease.
- Existing sequence/epoch/resume/replay and snapshot resync behavior remains;
  an unavailable/incomplete stream triggers snapshot re-sync.

## 7. Archive positioning

Archive remains an independent data-plane service, not part of the gateway or
account lifecycle:

- Dynamic CTP account add/remove/rotate does not start, stop or reconfigure
  archive.
- Node keeps its `archive_url` / `archive_token` references; history fallback
  supports HTTPS through the TLS-enabled HTTP client with optional custom
  client TLS under `[serve.archive_tls]` (CA, client cert/key, server_name).
- Node admin exposes `GET /admin/archive/status` which proxies archive health,
  status and tick service state.
- Archive HTTP can be configured with `[archive.http.tls]` (server certificate,
  optional mTLS client verification, custom CA/server name); non-loopback
  archive binds require TLS and an HTTP token.
- DuckDB remains single-writer; multiple nodes can read history from one
  archive, while tick collection/backfill jobs must have a single owner.

`archive.http.tls` example:

```toml
[archive.http.tls]
enabled = true
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/archive.pem"
key_file = "config/tls/archive.key"
server_name = "archive.internal"
verify_peer = true
require_client_cert = true
```

Archive also provides `GET /metrics`, `POST /v1/backup` (DuckDB
`EXPORT DATABASE` under `backup_dir`, with `archive.backup_keep` retention
pruning and `?keep=` override), offline staged restore via
`tqsdk-archive-cli restore <backup> --db <target> [--force]` (temporary import +
schema/row verification + atomic replace, old DB preserved as `.pre-restore-*`),
a single-writer daemon pid guard, and `archive.tick.source = "node"` to consume
node's shared-MD WebSocket stream (`node_url`/`node_account`/`node_token`)
instead of opening a duplicate TQ connection. The default remains `source =
"tq"`. Node admin proxies backup as `POST /admin/archive/backup?keep=N`.

## 8. Deployment and tests

- `scripts/build_backend.sh` builds and ships `tqsdk-agent` beside the other
  binaries. `board/apps/web` is built with pnpm and deployed to `<install>/web`
  by `deploy_backend.sh`; `scripts/tqsdk_web.py` serves it on loopback 18085 and
  proxies `/api/*` (including WebSocket `/api/stream`) and `/admin-api/*`.
- `deploy_backend.sh` is manager-mode only; it installs/restarts
  `tqsdk-agent`, `tqsdk-node`, `tqsdk-archived`, `tqsdk-web` plus alert,
  live-test, archive-backup, retention and cert-rotation unit templates,
  seeds examples only when absent, and rolls back binaries/web on health failure.
- `config/agent.toml.example` is seeded as `config/agent.toml` only when absent.
- Ops tooling includes alert dedup/silence/escalation/webhook retry, TLS cert
  CSR/signing/SAN-preserving rotation/expiry reporting, log/backup retention,
  Prometheus scrape/rule examples and an SSH reverse-tunnel helper for NAT hosts.
- Tests cover:
  - shared MD + multiple TD gateways, account isolation, dynamic admin add/delete
  - remote TLS gateway identity/lease enforcement
  - agent UDS lifecycle, token_file rotation, log rotation, orphan cleanup,
    metrics, process restart/recovery, secret redaction, file modes
  - remote mTLS agent control and node managed-gateway flow without storing
    credentials in node registry
  - admin token_file hot rotation/audit/metrics/HTTPS mTLS/CORS, archive backup
    proxy
  - option pricing/Greeks/IV and option chain/analytics/surface APIs
  - archive TLS, metrics, DuckDB export backups with retention/restore, and
    node shared-MD tick feed
  - transfer persistence/redaction, alert/retention script unit tests, web
    typecheck/unit tests/build, and CI manager fixture smoke
  - real CTP front/account connectivity, bank transfer and long broker soaks
    remain external environment checks.

## 9. Known limitations / next steps

- Certificate issuance/enrollment uses a local static CA with CSR generation/
  signing, automatic near-expiry leaf renewal (SAN-preserving) and expiry
  alerts; there is no built-in ACME client (external CA certificates can be
  enrolled through the CSR flow).
- Remote gateway data links use node → gateway direct TLS. NAT-only sites
  should use VPN/WireGuard or `scripts/reverse_ssh_tunnel.sh` (mTLS over reverse
  SSH forward); a native node-initiated reverse gateway transport is not
  implemented.
- Admin API supports loopback HTTP or TLS/mTLS bind, configurable CORS origins,
  CLI `scripts/tqsdk_admin.py` and the SolidJS web 管理 console; direct admin
  cross-origin access requires `admin.allowed_origins`.
- Per-account MD gateway override is not implemented; all accounts share the
  configured MD gateway.
- Real CTP bank transfer RPCs are implemented in the C++ bridge and forwarded by
  CTP TD gateways, but live bank channel behavior depends on the broker front
  and has not been validated against a real bank transfer.
- Legacy combined node mode and static `gw.toml` were removed; old deployments
  must migrate through admin API/provisioning and keep backups for rollback.
