# Phase 0 contracts

This directory freezes the observable C++ backend contract at
`main@7b75da12ee8ca599de87e219e5c9769b10f7c401` / `v0.5.1`.

```text
contracts/
├── README.md
├── inventory/                 machine-readable contract inventory
│   ├── manifest.json          baseline, counts, freeze rules, change process
│   ├── rest_node.json         55 node REST routes
│   ├── rest_archive.json      17 archive routes/listeners
│   ├── ws.json                3 client + 7 server WS messages
│   ├── ipc.json               21 frame types, bodies, services, payload shapes
│   ├── config.json            gw/node/archive keys, defaults, constraints
│   ├── db.json                SQLite/DuckDB files, tables, columns, indexes
│   └── serialization.json     NaN/null, timestamps, IDs, enums, field bitmaps
└── golden/                    deterministic captured corpus
    ├── manifest.json
    ├── ipc/frames.jsonl       25 canonical bodies x JSON + MessagePack
    ├── ws/messages.jsonl      strong-typed message serialization
    ├── ws/parse_errors.jsonl  malformed-input behavior (advisory)
    ├── ws/live_quote_flow.jsonl  welcome/subscribed/snapshot/injected diff
    └── rest/http.jsonl        45 in-process REST cases (MockMd + SimTd)
```

## Contract IDs

| Prefix | Surface |
|---|---|
| `REST-NODE-NNN` | node REST route |
| `REST-ARCHIVE-NNN` | archive REST route/listener |
| `WS-*` / message names | WebSocket protocol |
| `IPC-*` / frame names | IPC frame/body/service |
| `CFG-*` (group ids) | gw/node/archive config |
| `DB-*` | SQLite/DuckDB schema |

Every inventory entry carries its source-of-truth file. The checker verifies
that routes, `FrameType` codes, WS structs/discriminators, SQL files/tables,
config leaf keys, and enum spellings still exist in the checkout.

```bash
python3 tools/contract_inventory/check_contracts.py
```

## Golden record format

One compact JSON object per line:

```json
{
  "case_id": "rest.quote",
  "kind": "rest",
  "compare": "exact",
  "volatile_paths": [],
  "method": "GET",
  "path": "/quote/SHFE.rb2701",
  "request_body": null,
  "status": 200,
  "body": {"instrument_id": "SHFE.rb2701", "last_price": 3800.0}
}
```

`compare` modes:

- `exact` — keys, values, and types must match; volatile paths are masked.
- `shape` — the producer already stored a shape projection (objects keep keys,
  arrays keep length/item shapes, scalars become `"number"`/`"string"`/...).
- `advisory` — recorded for diagnostics; differences do not fail a diff.

`volatile_paths` uses dotted object paths (`process.pid`) with a recursive
field-name fallback for nested WS message arrays.

Each REST inventory route has `golden_cases`, an array of actual `case_id`
values in this corpus. An empty array means the route is frozen in the
inventory but its runtime golden case is still deferred. The checker verifies
that every referenced case exists and that manifest record counts match the
files.

## Commands

```bash
# 1. Inventory/source parity
python3 tools/contract_inventory/check_contracts.py

# 2. Build the C++ producer and regenerate/check the corpus
cmake --build build --target tqsdk-contract-capture
./build/tqsdk-contract-capture --out contracts/golden
./build/tqsdk-contract-capture --check --out contracts/golden

# 3. CTest gates
ctest --test-dir build -R 'ContractInventory|ContractGolden' --output-on-failure

# 4. Rust skeleton
cargo test --offline --manifest-path rust/Cargo.toml
cargo clippy --offline --manifest-path rust/Cargo.toml --all-targets -- -D warnings
cargo run --offline --manifest-path rust/Cargo.toml \
  -p tqsdk-contract-diff -- self-test --corpus contracts/golden
```

Or all of it:

```bash
./scripts/contract_check.sh
```

## Freeze rules

1. An implementation change alone must never change a route, frame type, WS
   discriminator, config key, or SQL column. Update the inventory and golden
   case in the same reviewed change.
2. Additive optional response fields are allowed; renames/removals are not.
3. Error strings are advisory unless a case is `compare=exact`; HTTP status and
   JSON shape are frozen.
4. `NaN`/non-finite doubles stay `null` on JSON/MessagePack; `null`/missing
   optional prices stay `kUnknownDouble`.
5. `serde_json::Value` is allowed only in the contract tooling and intentionally
   open wire payloads, never as the future Rust node's core data model.
6. Regenerating the corpus requires reviewing the byte-level diff. A regenerated
   corpus without an inventory change is suspicious.

## Frozen v0.5.1 quirks

These are real baseline behavior, not desired API design. Rust must match them
until a deliberate contract change is approved:

- `POST /pre-insert` returns a **single-element array**, not an object
  (`json{check}` in `http_routes_trading.cpp`).
- In single-account mode, `?account=missing` is accepted and mapped to the
  primary `TqApi`; the id is only validated by `MultiAccountManager`.
- Sim accounts start with unknown/null account fields until the first Sim trade
  diff; `/account` can therefore return null numeric fields while `ready=true`.
- `/metrics` and `/trading-status` contain volatile fields; they are captured as
  `shape` cases.
- Reserved IPC frames (`Snapshot`, `Diff`, `QueryOrders`, `QueryOrdersAck`) use
  opaque pass-through bodies.

## Current coverage and deliberate gaps

Covered by corpus:

- all IPC frame types in both encodings, including NaN-price command roundtrip;
- all WS message types, malformed-input errors, and a live quote flow;
- health/readiness, quotes/ticks, account/trading snapshots, cache status,
  tasks/risk, validation errors, and single-account routing;
- archive REST inventory and all schemas are frozen, but archive runtime golden
  cases are deferred to the optional archive phase.

Deferred to Phase 0.1 / later phases:

- catalog-loaded REST responses and option-chain/analytics values;
- real CTP callback ordering, settlement/transfer success payloads;
- archive DuckDB query golden rows and job lifecycle;
- config parse-output golden JSON for every shipped fixture;
- sustained WS backpressure/slow-consumer timing cases.
