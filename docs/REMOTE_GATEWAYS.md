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
- legacy combined MD+TD single-gateway configs remain supported when manager
  mode is disabled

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

Legacy configuration (`[[accounts]] id/ipc` + `[ipc.*]`) continues to work when
neither `[admin]`, `[manager]`, `[[hosts]]`, `[[gateways]]` nor any
`td_gateway` account is configured.

New topology example:

```toml
primary_account = "ctp-a"

[manager]
enabled = true
registry_file = "run/registry.json"
controller_id = "node-main"
shared_md_gateway = "md-main"

[admin]
enabled = true
bind = "127.0.0.1"       # admin bind must be loopback; use SSH tunnel/reverse proxy for remote access
port = 18084
token = "replace-with-admin-token"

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
- In manager mode every `[[accounts]]` entry must have `td_gateway`; legacy
  `ipc` accounts are rejected in that mode.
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

[agent.tls]
enabled = true
ca_file = "config/tls/ca.pem"
cert_file = "config/tls/agent.pem"
key_file = "config/tls/agent.key"
server_name = "agent-a.internal"
verify_peer = true
require_client_cert = true
```

Agent HTTP API (all `/v1/*` routes require `x-tqsdk-agent-token` or
`Authorization: Bearer <token>`, plus mTLS when configured):

- `GET /healthz`
- `GET /v1/info`
- `GET /v1/gateways`
- `GET /v1/gateways/{id}`
- `PUT /v1/gateways/{id}` body: `ManagedGatewaySpec`
- `POST /v1/gateways/{id}/restart`
- `DELETE /v1/gateways/{id}`

The agent writes gateway config (`gateways/<id>.toml`, `0600`), process logs
(`logs/<id>.log`, `0600`), CTP flow directories (`flows/`, `0700`), and
supervises the gateway child with restart backoff. Deleting a gateway stops the
child and removes its config. Process output never includes CTP credentials in
API responses or status objects.

## 5. Node admin API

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

Optional future work: archive may consume the node's shared MD stream instead
of opening its own TQ connection; this is intentionally not coupled to the
current account lifecycle.

## 8. Deployment and tests

- `scripts/build_backend.sh` builds and ships `tqsdk-agent` beside the other
  binaries.
- `deploy/systemd/tqsdk-agent.service` is installed by
  `deploy_backend.sh --install-units`; enable it explicitly when using agent
  managed gateways. The legacy single-gateway deployment does not require it.
- `config/agent.toml.example` is seeded as `config/agent.toml` only when absent.
- Tests cover:
  - shared MD + multiple TD gateways, account isolation, dynamic admin add/delete
  - remote TLS gateway identity/lease enforcement
  - agent UDS lifecycle, process restart/recovery, secret redaction, file modes
  - remote mTLS agent control and node managed-gateway flow without storing
    credentials in node registry
  - archive TLS validation and HTTPS/mTLS API

## 9. Known limitations / next steps

- Certificate issuance/enrollment is static PKI (operator-provided CA and leaf
  certificates); there is no built-in CSR/ACME enrollment endpoint yet.
- Remote gateway data links use node → gateway direct TLS. NAT-only sites
  should use VPN/WireGuard (reverse gateway mode is not implemented).
- Admin API is loopback-only; remote admin should use an SSH tunnel or TLS
  reverse proxy.
- Per-account MD gateway override is not implemented; all accounts share the
  configured MD gateway.
- Agent supervises child processes directly; systemd template supervision mode
  remains optional future work (agent itself runs under systemd).
- Archive shared-MD feed consumption is optional future work; current archive
  keeps its independent TQ tick collector.
