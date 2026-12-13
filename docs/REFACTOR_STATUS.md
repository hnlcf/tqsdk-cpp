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
- Historical C++ docs/scripts removed; use the `legacy-cpp` branch if needed.

## Known limitations

- IPC TLS/mTLS is implemented for TCP, but has no end-to-end certificate test yet.
- Multi-account has actor/IPC routing; a real two-gateway integration run is
  still required, and `/accounts` currently exposes non-primary account data
  only through its routed actor.
- Active runtime coverage is migrated as documented in `TEST_MIGRATION.md`;
  legacy tests for removed components remain on `legacy-cpp`.
- CTP settlement query/confirm/status RPCs are implemented; bank transfer RPCs
  remain unsupported.
- Real CTP front/account integration and soak tests remain external.
- CI workflows and release packaging have not yet run on GitHub for this tree.
