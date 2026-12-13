# Minimal CTP bridge

`libtqsdk_ctp_bridge.so` is the only C++ component kept in this repository.
It contains no node, archive, backtest, IPC, or generic gateway code.

## Boundary

```text
Rust tqsdk-gateway
      │  C ABI, linked at build time
      ▼
libtqsdk_ctp_bridge.so
      │  raw CThostFtdcMdSpi / CThostFtdcTraderSpi
      ▼
thostmduserapi_se / thosttraderapi_se
```

The shared library links only:

- `ctp_md`
- `ctp_trader`
- `nlohmann_json`
- libc/libstdc++

It does not link Boost, OpenSSL, DuckDB, SQLite, tqsdk_base, or tqsdk_ipc.

## ABI

Header: `ctp/include/tqsdk/ctp_bridge.h`.

```c
TqCtpBridge* tq_ctp_create(const char* config_json);
void         tq_ctp_destroy(TqCtpBridge*);
int          tq_ctp_start(TqCtpBridge*);
void         tq_ctp_stop(TqCtpBridge*);
void         tq_ctp_set_callback(TqCtpBridge*, TqCtpEventCallback, void* user);
int          tq_ctp_subscribe_quotes(TqCtpBridge*, const char* symbols_json);
int          tq_ctp_release_quotes(TqCtpBridge*, const char* symbols_json);
int          tq_ctp_insert_order(TqCtpBridge*, const char* request_json);
int          tq_ctp_cancel_order(TqCtpBridge*, const char* request_json);
int          tq_ctp_request_snapshot(TqCtpBridge*);
int          tq_ctp_request_service(TqCtpBridge*, const char* request_json);
```

Events are JSON strings delivered on CTP callback threads. The Rust
trampoline only sends them into an `mpsc` channel; no Tokio work runs on a
CTP thread.

Event forms:

```json
{"type":"md","kind":"diff","data":{"quotes":{...}}}
{"type":"md","kind":"disconnected","error":3}
{"type":"td","kind":"diff","data":{"trade":{...}}}
{"type":"td","kind":"snapshot","ready":true,"data":{"trade":{...}}}
{"type":"ack","rid":"...","success":true,"order_id":"...","error_msg":""}
{"type":"error","error":"..."}
```

## Encoding

CTP string fields are GB18030/GBK, not UTF-8. Every CTP string crosses the
boundary through `text()`, which:

1. validates UTF-8 first;
2. converts GB18030 to UTF-8 with `iconv` when needed;
3. replaces invalid bytes with `?` if conversion fails.

This prevents `nlohmann::json::dump()` from throwing on CTP error messages,
instrument names, or status text.

JSON config and events are always UTF-8.

## Errors

Errors are returned to Rust through both ABI return values and events:

- `tq_ctp_create` returns `nullptr` for invalid JSON/config;
- command functions return non-zero when not started or rejected;
- CTP callback errors are emitted as `{"type":"error","error":"..."}`;
- failed insert/cancel attempts also emit an `ack` with `success:false`.

Rust maps non-zero returns to `Result::Err`; it never silently retries a
rejected order.

## Build

```bash
cmake -S . -B build-ctp2 -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE="$VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" \
  -DVCPKG_MANIFEST_MODE=ON
cmake --build build-ctp2 -j
ctest --test-dir build-ctp2 --output-on-failure
```

Rust links the library at build time. No `dlopen`/`libloading` path remains.

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo build -p tqsdk-gateway
```

`crates/tqsdk-gateway/build.rs` searches, in order:

1. `TQSDK_CTP_BRIDGE_LIB_DIR`
2. `build-ctp2/`
3. `build-ctp/`
4. `build/`

and emits `rustc-link-search`, `rustc-link-lib`, and an RPATH. The binary has
a `NEEDED` entry for `libtqsdk_ctp_bridge.so.0`; a missing library or symbol
fails the build instead of failing at runtime.
