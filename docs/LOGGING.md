# Logging

The Rust backend uses `tracing` with module targets.

## Defaults

- `tqsdk-gw` defaults to:
  `info,tqsdk_gateway=debug,tqsdk_ipc=debug`
- `tqsdk-node` defaults to:
  `info,tqsdk_node=debug,tqsdk_serve=debug,tqsdk_catalog=debug`
- `tqsdk-archived` defaults to:
  `tqsdk_archive=debug,tower_http=info`

Override with `RUST_LOG`:

```bash
RUST_LOG=tqsdk_gateway=trace,tqsdk_ipc=trace ./dist/backend/bin/tqsdk-gw -c config
RUST_LOG=tqsdk_node=trace,tqsdk_serve=trace,tqsdk_catalog=debug ./dist/backend/bin/tqsdk-node -c config
RUST_LOG=tqsdk_archive=trace,tower_http=info ./dist/backend/bin/tqsdk-archived -c config/archive.toml
```

## Key events

Gateway:

- adapter selection and IPC transport/TLS mode
- TCP/UDS listen address
- node hello/handshake
- subscription and command/service requests
- IPC session disconnect and heartbeat timeout

Node:

- config summary, account count and primary account
- account actor startup
- IPC connect/reconnect and hello
- market/trade frame sequence numbers
- gateway disconnect/error events
- catalog local load/download/refresh
- HTTP request method/path/status/latency
- WebSocket client lifecycle

Archive:

- DuckDB initialization
- HTTP bind/token requirement
- job queued/done/failed
- tick collector start/connect/stop/flush

## Security

Do not log:

- passwords
- auth codes
- tokens
- full gateway/TQ URLs containing credentials

CTP order logs include rid/instrument/volume, but not account password.
