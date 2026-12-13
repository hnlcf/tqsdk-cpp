# Configuration map

| File | Consumer | Notes |
|---|---|---|
| `gw.toml` | `tqsdk-gw` | gateway entrypoint, IPC server, adapter selection |
| `node.toml` | `tqsdk-node` | local/deployment file; usually untracked |
| `node.toml.example` | `tqsdk-node` | tracked template |
| `archive.toml` | `tqsdk-archived` | local/deployment file; usually untracked |
| `archive.toml.example` | `tqsdk-archived` | tracked template |
| `ipc/*.toml` | gw + node | shared IPC group examples |
| `shared/tq_md.toml` | gw | TQ MD endpoint |
| `shared/tq.toml` | gw | TQ TD account; auth section is reserved |
| `shared/ctp.toml` | gw | CTP account/fronts |
| `shared/sim.toml` | gw | SimTd initial state |
| `shared/cache.toml` | node | catalog sources (symbols/continuous/holiday) |
| `live.local.env.example` | scripts | environment template; copy to `live.local.env` |

## Rules

- `gw` does not read node/archive config.
- `node` does not read gateway/archive config.
- `archive` does not read node/gateway config.
- Only `node` downloads catalog data.
- `archive` reads `archive.symbols_file`, normally `run/symbol.json`.
- Never commit `config/*.local.env`, `config/shared/*.real.toml`, or real credentials.
- `archive.toml` and `node.toml` at the repository root are local deployment files; the `*.example` files are the tracked reference.

## Removed/ignored legacy keys

The Rust implementation ignores unknown TOML keys. Do not rely on these legacy
groups:

- node `[history]`, `[tick_sink]`, `[audit]`, `[runtime]`
- node `[cache]` top-level `file` and `[cache.kline]` / `[cache.tick]`
- archive `[archive.daemon]`, `[archive.proxy]`, `request_interval_ms`,
  `kline_run_at`, ingest/tick-socket HTTP keys
- archive tick `subscribe_chunk`, writer/rotation/compaction keys
