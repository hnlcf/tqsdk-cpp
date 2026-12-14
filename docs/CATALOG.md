# Catalog ownership

`tqsdk-catalog` is the single owner of remote catalog data:

- `symbol.json`
  - default: `https://openmd.shinnytech.com/t/md/symbols/symbol.json`
- `continuous_table.json`
  - default: `https://files.shinnytech.com/continuous_table.json`
- `shinny_chinese_holiday.json`
  - default: `https://files.shinnytech.com/shinny_chinese_holiday.json`

## Refresh behavior

1. A mutex serializes full and per-source refreshes.
2. A shared `ureq::Agent` with bounded connect/read/write timeouts downloads
   enabled sources with retries and identity-encoding fallback.
3. Parse and validate every complete JSON payload before replacing any file.
4. Write each cache file to a unique `create_new` temporary file, `fsync` it,
   then rename atomically over the old cache.
5. Swap the in-memory snapshot in one write-lock critical section only after
   all writes succeed.
6. Keep the old files and snapshot if download, validation or writing fails.

A truncated `symbol.json` is rejected rather than replacing a valid cache.

## Ownership

- `tqsdk-node` starts the catalog refresh loop and serves:
  - `/catalog/status`
  - `/catalog/instruments`
  - `/catalog/instruments/{id}`
  - `/catalog/options/products`
  - `/catalog/option-chain/{underlying}`
  - `/holiday/status`
- `tqsdk-archive` reads the same local `symbols_file`; it does not download.
  If the configured file is missing, it falls back to `run/symbol.json`.

## Configuration

The node uses the existing `[cache.*]` groups:

```toml
[cache.instruments]
enabled = true
file = "run/symbol.json"
url = "https://openmd.shinnytech.com/t/md/symbols/symbol.json"

[cache.continuous]
enabled = true
file = "run/continuous_table.json"
url = "https://files.shinnytech.com/continuous_table.json"

[cache.holiday]
enabled = true
file = "run/shinny_chinese_holiday.json"
url = "https://files.shinnytech.com/shinny_chinese_holiday.json"
```

`archive.symbols_file` should point at the catalog output, normally
`run/symbol.json`.
