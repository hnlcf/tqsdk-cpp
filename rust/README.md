# Rust contract tooling (Phase 0)

This workspace is **not** the Rust node implementation. It contains the
test-only scaffolding that every later Rust migration phase must use:

```text
rust/
├── crates/tqsdk-contract       typed inventory/corpus loader, normalization, diff
└── crates/tqsdk-contract-diff  CLI: check, self-test, diff
```

The C++ capture producer lives at `tools/contract_capture/` and writes
`contracts/golden/`. The inventory/source checker lives at
`tools/contract_inventory/check_contracts.py`.

## Commands

```bash
cargo test --offline --manifest-path rust/Cargo.toml
cargo clippy --offline --manifest-path rust/Cargo.toml --all-targets -- -D warnings

cargo run --offline --manifest-path rust/Cargo.toml \
  -p tqsdk-contract-diff -- check --corpus contracts/golden

cargo run --offline --manifest-path rust/Cargo.toml \
  -p tqsdk-contract-diff -- self-test --corpus contracts/golden

# Phase 1+: compare the C++ baseline corpus with a Rust-produced corpus.
cargo run --offline --manifest-path rust/Cargo.toml \
  -p tqsdk-contract-diff -- diff \
  --baseline contracts/golden --candidate /tmp/rust-node-golden
```

Exit codes: `0` clean, `1` hard difference/missing/extra case, `2` load or
usage error. Advisory differences never fail a run.

## Corpus rules

- One JSON object per line in each `.jsonl` file.
- Every record has `case_id`, `compare` (`exact|shape|advisory`), and
  `volatile_paths`.
- Capture tools mask volatile fields before writing. The diff library masks
  them again on both sides, so baseline-vs-candidate comparison is stable.
- `compare=shape` means the producer already stored a shape projection; the
  stored payload is compared exactly. Use `tqsdk_contract::shape_of` to produce
  the same projection as the C++ tool.
- `compare=advisory` differences are reported but do not fail.

## `serde_json::Value` boundary

`serde_json::Value` is deliberately confined to this tooling workspace and to
intentionally open wire payloads (for example `MarketDataPushBody.data`).
The future Rust node core must use typed domain structs/enums, not
`serde_json::Value` as its internal data model.

## Where this fits

Phase 0 only freezes the C++ baseline. Phase 1 uses the same corpus with a Rust
read-only node capture. Phase 2 adds trade-flow cases. No runtime process,
REST/WS wire format, IPC frame, config key, or DB schema is changed here.
