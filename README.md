# TqSdk Rust + minimal CTP bridge

This repository is the post-C++-migration tree.

The only C++ code left is a self-contained CTP bridge; all business state,
data merging, HTTP/WebSocket serving, archive, and TQ integration live in Rust.

## Layout

```text
CMakeLists.txt              workspace/build wrapper
Cargo.toml                 Rust workspace root
Cargo.lock                 Rust lockfile
ctp/                        CTP-only C++ subtree
  CMakeLists.txt
  include/tqsdk/ctp_bridge.h
  src/ctp_bridge.cpp
  tests/ctp_bridge_abi_test.cpp
  third_party/ctp/

rust/
  crates/tqsdk-ipc/         IPC frame/body/sequence
  crates/tqsdk-domain/      quotes, klines, ticks, patches, trading state
  crates/tqsdk-catalog/     symbol/continuous/holiday catalog downloader
  crates/tqsdk-gateway/     TQ / Sim / CTP gateway + FFI
  crates/tqsdk-node/        node runtime
  crates/tqsdk-serve/       REST + WebSocket actor
  crates/tqsdk-archive/     native archive daemon / DuckDB / history / ticks
  crates/tqsdk-contract/    frozen contract inventory checks

contracts/                  Rust contract fixtures
config/                     deployment config (local overrides stay uncommitted)
board/                      web/desktop frontend
docs/                       current bridge/boundary docs
docs/legacy/                historical C++ documentation
scripts/                    CTP/smoke helpers
scripts/legacy/             historical C++ scripts
```

## One-shot backend build

```bash
./scripts/build_backend.sh              # release build
./scripts/build_backend.sh --test       # build + CTest + cargo test
./scripts/build_backend.sh --debug --clean
```

Output is `dist/backend/` with binaries, CTP bridge, CTP runtime libs, and the
C ABI header. The script finds vcpkg via `VCPKG_ROOT`, `./vcpkg`, or common
local locations; set `VCPKG_TOOLCHAIN_FILE` to override.

## Build

### 1. CTP bridge

```bash
cmake -S . -B build-ctp2 -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE="$VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" \
  -DVCPKG_MANIFEST_MODE=ON
cmake --build build-ctp2 -j
ctest --test-dir build-ctp2 --output-on-failure
```

The bridge links only CTP SDK + nlohmann-json.

### 2. Rust

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo test --offline
cargo clippy --offline --all-targets -- -D warnings
cargo fmt --all -- --check
```

Integration tests cover multi-account routing, IPC mTLS certificates, mock TQ
reconnect/resubscribe, and mock gateway reconnect. Archive native tests require
the `duckdb` CLI (`TQSDK_DUCKDB_BIN` can override it). Coverage is available via
`./scripts/coverage.sh` after installing `cargo-llvm-cov`.

The gateway binary links `libtqsdk_ctp_bridge.so` at build time; there is no
`dlopen`/`libloading` fallback. A missing bridge library fails the Rust build.

IPC TLS/mTLS is configured under `[ipc.<group>.tls]`; `gateway_cert_file` /
`gateway_key_file` are used by the gateway and `node_cert_file` /
`node_key_file` by the node. Non-loopback TCP should use TLS.

## Run (development)

```bash
export TQSDK_CTP_BRIDGE_LIB_DIR="$PWD/build-ctp2"
cargo run --offline -p tqsdk-node --bin tqsdk-node -- -c config
cargo run --offline -p tqsdk-gateway --bin tqsdk-gw -- -c config
```

The exact config files and CTP front/account values are deployment-specific;
`config/archive.toml`, `config/node.toml`, and `scripts/run_live.sh` are
developer-local and intentionally not tracked as generated state.

## Current status

- CTP bridge: raw SPI, GB18030→UTF-8, structured errors, ABI version
- Rust: typed domain/IPC, actor-based serve, native archive
- CTP real-front integration and long-running soak are still external
  environment tests; run them against the real account before production.
