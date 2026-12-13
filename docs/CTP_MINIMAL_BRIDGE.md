# CTP 最小桥接设计

## 结论

当前 `tqsdk-ctp-shim` 仍然复用了整套 `CtpMdGateway` / `CtpTdGateway` 和 `tqsdk_base` / `tqsdk_ipc`，不符合最终“最小 CTP C++”目标。最终应改为：

```text
Rust gateway
   │  C ABI (libtqsdk_ctp_bridge.so)
   ▼
最小 C++ CTP bridge
   ├── CThostFtdcMdApi + CThostFtdcMdSpi
   ├── CThostFtdcTraderApi + CThostFtdcTraderSpi
   └── JSON event callback
```

C++ 不再拥有账户/订单/持仓状态，不实现 IPC、hub、配置体系、业务重连；这些全部留在 Rust。

## C ABI

```c
typedef struct TqCtpBridge TqCtpBridge;
typedef void (*TqCtpEventCallback)(void* user, const char* event_json);

TqCtpBridge* tq_ctp_create(const char* config_json);
void          tq_ctp_destroy(TqCtpBridge*);
int           tq_ctp_start(TqCtpBridge*);
void          tq_ctp_stop(TqCtpBridge*);

void tq_ctp_set_callback(TqCtpBridge*, TqCtpEventCallback, void* user);

int tq_ctp_subscribe_quotes(TqCtpBridge*, const char* symbols_json);
int tq_ctp_insert_order(TqCtpBridge*, const char* order_json);
int tq_ctp_cancel_order(TqCtpBridge*, const char* order_json);
int tq_ctp_request_snapshot(TqCtpBridge*);
int tq_ctp_request_service(TqCtpBridge*, const char* request_json);
```

事件统一为 JSON 字符串：

```json
{"type":"md","kind":"diff","data":{"quotes":{...}}}
{"type":"td","kind":"snapshot","ready":true,"data":{"trade":{...}}}
{"type":"ack","rid":"...","success":true,"order_id":"...","error_msg":""}
{"type":"error","error":"..."}
```

C ABI 只负责 CTP 结构体 -> JSON 的翻译，不依赖 nlohmann 以外的 C++ 业务库。
回调可能在 CTP 线程触发；Rust 侧必须只做 channel send，不得在回调里进入 async runtime。

## Rust 侧

- `tqsdk-gateway/src/ctp_ffi.rs`：
  - `extern "C"` 声明
  - callback trampoline：`user` 指向 Rust `CtpSink`，只 `mpsc::unbounded_send`
  - `CtpBridge` RAII 包装，禁止跨线程释放
- 保留现有 `ctp.rs` 的 hub/TradingState/ack 逻辑，把子进程 transport 替换为 FFI transport。
- fake bridge 测试：Rust 提供 C ABI test double，验证事件/命令路径。
- 真实 CTP 联调可选，通过 `TQSDK_ENABLE_CTP=ON`。

## 最小 C++ 依赖

只保留：

- CTP headers
- `libthostmduserapi_se.so`
- `libthosttraderapi_se.so`
- nlohmann/json（仅 JSON 序列化）
- C++ 标准库

删除对以下内容的依赖：

- `tqsdk_base`
- `tqsdk_ipc`
- `CtpMdGateway` / `CtpTdGateway`
- Boost.Asio / Beast
- spdlog/CLI11/toml++
- 任何 node/serve/archive 代码

## 验收

1. `nm -D libtqsdk_ctp_bridge.so` 只暴露 `tq_ctp_*`；
2. C++ bridge 不链接 `tqsdk_base` / `tqsdk_ipc`；
3. Rust fake bridge 单测通过；
4. 真实 CTP 前置登录、行情、报单、撤单、快照 smoke；
5. 最终删除旧 CTP gateway 类族和 C++ 测试，只保留 bridge ABI smoke。

> 当前 `tools/ctp_shim` 和 `tqsdk_ctp_min` 仅作为迁移期验证，不是最终形态。

## 链接策略

最终不推荐用 `dlopen` 查找固定依赖的 CTP bridge。应采用构建期链接：

- Cargo feature：`ctp-ffi`
- `build.rs`：
  - 读取 `TQSDK_CTP_BRIDGE_LIB_DIR`
  - 否则查找 `build-ctp/`、`build/`
  - `cargo:rustc-link-search=native=...`
  - `cargo:rustc-link-lib=dylib=tqsdk_ctp_bridge`
- 安装时把 `libtqsdk_ctp_bridge.so` 放在 binary 同目录，并通过 RPATH `$ORIGIN` 解析；
- 缺少库或符号时在构建期失败，而不是运行时才发现；
- `dlopen` 只保留给“可选插件/多 bridge 实现”场景，不作为默认 CTP 依赖加载方式。

当前 `tqsdk-gateway/src/ctp_ffi.rs` 的 `libloading` 路径是迁移期实现，最终应替换为直接链接。
