# Contract fixtures

This directory is a static regression baseline for the IPC/REST/WS wire
contracts. It is consumed by Rust tests only.

```text
golden/       frozen JSONL cases used by tqsdk-ipc and tqsdk-domain tests
inventory/    human-readable contract inventory used by tqsdk-contract tests
```

`tqsdk-contract` validates the inventory and golden schema. There is no C++
capture producer in this tree; the frozen corpus is maintained by updating the
JSON files directly and is checked with:

```bash
cargo test -p tqsdk-contract
```

`tqsdk-ipc` and `tqsdk-domain` tests also load `contracts/golden` directly.
