# Refactor status

## Completed

- C++ is isolated under `ctp/` and contains only the raw CTP bridge.
- Rust owns IPC, domain state, gateway orchestration, REST/WS, archive.
- CTP bridge links only CTP SDK + nlohmann-json.
- CTP events use GB18030→UTF-8 conversion and structured error events.
- CTP ABI version is `1`; Rust checks it at startup.
- Rust links `libtqsdk_ctp_bridge` at build time (no `dlopen`).
- Serve supports optional bearer/X-Tqsdk-Token auth.
- Archive supports history jobs, tick ingest, real tick compaction, and
  cancellation checks.
- Historical C++ docs/scripts removed; use the `legacy-cpp` branch if needed.

## Open items

- IPC TLS/mTLS is implemented for TCP; configure `[ipc.<group>.tls]` with CA and role cert/key.
- Multi-account runtime: each account has its own Actor/IPC connection; HTTP/WS
  `?account=` routing is implemented through the primary router.
- Legacy C++ tests for removed components are archived on `legacy-cpp`; active
  runtime coverage is migrated as documented in `TEST_MIGRATION.md`.
- CTP settlement query/confirm/status RPCs are implemented; bank transfer RPCs remain unsupported.
- Real CTP front/account integration and soak tests remain external.
