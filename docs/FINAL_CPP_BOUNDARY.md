# 最终 C++ 边界

最终目标：主分支只保留 CTP 相关 C++，其余 C++ 在 Rust 行为验证完成后删除。

## 保留

- `third_party/ctp/` CTP SDK headers/libs
- `include/tqsdk/gateway/ctp/`
- `src/gateway/ctp/`
- `tools/ctp_shim/`（最终替换为 `libtqsdk_ctp_bridge.so` C ABI；当前 JSON-lines shim 仅为迁移期）
- CTP only 的 CMake target
- CTP 相关 C++ 测试：
  - `tests/gateway/ctp_mapping_test.cpp`
  - `tests/gateway/ctp_query_pipeline_test.cpp`
  - `tests/gateway/ctp_order_store_test.cpp`
  - `tests/gateway/ctp_fault_injection_test.cpp`
- CTP shim 必须的最小依赖源码（不得再拉入 node/archive/serve 业务代码）

## 删除

其余 C++：

- `src/adapters/`（TQ/mock/sim/archive 等）
- `src/node/`
- `src/serve/` / HTTP/WS 业务层
- `src/gateway/` 中非 CTP 部分
- `src/archive/`
- `src/backtest/`
- `src/ipc/`（Rust 已有 IPC 实现）
- `apps/` 中非 CTP shim 入口
- 对应 `tests/`（除 CTP 测试）
- 对应 C++ 公共库（`tqsdk_base`/`tqsdk_core` 等，按 CTP 实际依赖收缩）

最终 C++ 编译单元只服务于 `tqsdk-ctp-shim`。

## 测试淘汰规则

1. 先给 Rust 实现补行为测试；
2. Rust 测试与 C++ 测试双跑；
3. 双跑通过后，删除对应 C++ 测试和实现；
4. 纯内部实现测试（如 C++ Channel、SQL catalog、C++ DataManager）不迁移，直接随实现删除；
5. 契约/用户可见行为测试迁移为 Rust：
   - REST/WS 字段与错误
   - IPC frame/msgpack
   - TQ request/response
   - archive HTTP/schema/jobs
   - trading/risk/task 行为
   - CTP shim 协议与 Rust CTP adapter
6. `tqsdk-cpp-compat` 是过渡工具，只用于删除前最后一轮双跑；最终必须删除。
7. CI 最终只允许：
   - CTP C++ tests
   - Rust workspace tests
   - Rust↔C++ CTP shim parity

## 删除顺序

1. TQ/MD/TD、mock/sim、archive 的 Rust 测试补齐；
2. 删除 C++ adapters、archive、serve、node 测试；
3. 删除 C++ 非 CTP 实现；
4. 删除 `tqsdk-cpp-compat`；
5. 收缩 CMake 到 CTP shim；
6. 保留 `legacy-cpp` 分支作为完整 C++ 存档。
