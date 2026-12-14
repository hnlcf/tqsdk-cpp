# Refactor status

## Completed

- C++ is isolated under `ctp/` and contains only the raw CTP bridge.
- Rust owns IPC, domain state, gateway orchestration, REST/WS, archive.
- CTP bridge links only CTP SDK + nlohmann-json.
- CTP events use GB18030→UTF-8 conversion and structured error events.
- CTP ABI version is `1`; Rust checks it at startup.
- Rust links `libtqsdk_ctp_bridge` at build time (no `dlopen`).
- `tqsdk-catalog` owns remote symbol.json, continuous table, and holiday
  download/validation/atomic refresh; node serves catalog endpoints.
- Serve supports optional bearer/X-Tqsdk-Token auth.
- Archive supports history jobs, tick ingest, real tick compaction, and
  cancellation checks.
- Archive jobs persist to `archive.jobs_file` (`run/jobs.json` default),
  expose `progress`, mark restarted queued/running jobs as `interrupted`, and
  support `resume` filtering by `series_state.history_complete`; the CLI
  accepts `--resume`.
- Archive HTTP integration tests cover `/v1/klines`, `/v1/coverage`,
  `/v1/ticks`, `/v1/ticks/ingest`, `/v1/jobs`, cancel, job persistence, and
  tick service start/stop/status.
- Node `/kline?before=...` proxies synchronous history pages to the archive
  API; live/no-`before` klines remain in memory.
- Multi-account has per-account Actor + IPC + TradingService/TaskManager
  routing. A two-gateway integration test covers `?account=` quotes, accounts,
  orders, cancels, and target tasks.
- IPC TLS/mTLS has end-to-end certificate tests (valid mutual auth, untrusted
  client certificate, unexpected server name) with committed test-only certs.
- CTP order/cancel state has automated tests for ack deduplication, empty
  order-ref fallback, rejected requests, and snapshot-loaded cancel identity.
- TQ MD/TD reconnect/state tests exercise login, snapshots, order/cancel
  frames, reconnect re-login, and MD resubscription against a mock PMD
  websocket server.
- Node runtime tests cover resume epoch/sequence retention, desired
  subscription merge/release, stream gap tracking, and reconnect resubscribe.
- Serve tests cover tasks/algos, flatten/roll/reverse, cancel-all,
  settlement/transfer service routing, pre-insert checks, and risk limits.
- Configuration `Debug` implementations redact passwords, auth codes, and
  tokens; tests assert credentials do not appear in debug output.
- CI installs the DuckDB CLI, runs format/clippy checks, CTest, workspace tests
  (including DuckDB native tests), and reports `cargo-llvm-cov` coverage.
- Historical C++ docs/scripts removed; use the `legacy-cpp` branch if needed.

## Known limitations

- CTP settlement query/confirm/status RPCs are implemented; bank transfer RPCs
  (`transfer.*`) remain unsupported and return an explicit service error (HTTP
  502 through the node).
- Non-CTP trading adapters return `service ... is not supported` for service
  RPCs; TQ TD does not implement settlement/transfer services.
- Option analytics/surface endpoints intentionally return HTTP 501; dynamic
  account create/delete endpoints return 501; cache status endpoints report
  disabled. Accounts come from `node.toml [[accounts]]`, and historical klines
  are served through the archive instead of a node cache.
- Real CTP front/account integration, multi-gateway broker accounts, and
  long-running soak tests remain external environment tests.
- CI workflows, release packaging, and coverage artifacts were updated but the
  first GitHub-hosted run is still pending.
- If a credential was ever logged in the past, rotate it at the broker and
  remove old root-owned systemd journal archives with administrator privileges;
  file permissions for deployment configs should stay `0600`.
