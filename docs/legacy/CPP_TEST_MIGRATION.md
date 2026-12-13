# C++ 测试迁移矩阵

C++ 基线：`ctest` 共 455 个测试项，其中 414 个 `TEST()` 用例，分布在 86 个文件。
Rust 迁移不追求文件名一一对应，而是按“同一行为、同一 golden”归并。

## 已迁移

| C++ | Rust | 状态 |
|---|---|---|
| `tests/data/diff_merge_test.cpp` | `crates/tqsdk-domain/tests/diff_merge.rs` | 已迁移 8 个核心用例：quote 单字段/多字段/整数转 double/增量、order 生命周期、重复全量 order、trade 追加、position/account 合并 |
| `tests/archive/archive_test.cpp` 中 period catalog | `crates/tqsdk-archive/src/lib.rs` 单测 | 已迁移周期表与未知周期 |
| Archive DB 基本读写 | `crates/tqsdk-archive/tests/native_db.rs` | 已迁移 schema/upsert/page/coverage 路径 |
| IPC frame/msgpack | `crates/tqsdk-ipc/tests/golden_msgpack.rs` | 已有 golden，与 C++ contract capture 对齐 |
| Gateway hub resume/replay | `crates/tqsdk-gateway/tests/hub.rs` | 已迁移核心 replay 用例 |
| Sim TD 撮合 | `crates/tqsdk-gateway/tests/sim_td.rs` | 已迁移基本挂单/撤单/成交 |
| Serve surface | `crates/tqsdk-serve/tests/readonly_surface.rs` | REST/WS 核心面已覆盖 |

## 下一批

1. `tests/data/*` → `tqsdk-domain`：
   - `kline_store_test`、`tick_store_test`、`entity_store_test`
   - `data_series_test`、`continuous_table_test`
2. `tests/gateway/tq_*` → `tqsdk-gateway`：
   - `tq_protocol_test`、`tq_md_protocol_test`、`tq_md_reconnect_test`
   - `tq_td_gateway_test`
3. `tests/gateway/ctp_*` → CTP shim/Rust adapter：
   - `ctp_mapping_test`、`ctp_query_pipeline_test`、`ctp_order_store_test`
4. `tests/serve/*` → `tqsdk-serve`：
   - `ws_protocol_test`、`ws_stream_test`、`ws_fuzz_test`
   - `multi_account_http_test`、`option_http_test`
5. `tests/trading/*` → `tqsdk-serve/src/risk.rs`、`trading.rs`、`tasks.rs`：
   - risk rules、advanced order mapping、trading calendar、algo/order tasks
6. `tests/channel/*` → 新增 Rust channel/mpsc 等价测试
7. `tests/process/*` → Rust process/integration harness

## 迁移规则

- 每个 C++ 用例先保留原 golden/输入，不重写期望值。
- 断言改成 Rust 具体类型，避免继续 `Value` 字符串断言。
- 网络/CTP/TQ 用例标记 `#[ignore = "network"]`，由专门脚本运行。
- 每批迁移后跑：
  - `cargo test --offline`
  - `cargo clippy --offline --all-targets -- -D warnings`
  - C++ 原测试仍保留，直到对应 Rust 测试通过双跑。

## 新增迁移

| C++ | Rust | 状态 |
|---|---|---|
| `tests/gateway/tq_protocol_test.cpp` 的请求字段契约 | `crates/tqsdk-gateway/src/tq_protocol.rs` `request_tests` | peek/subscribe/set_chart/insert_order wire 名称与枚举值已覆盖 |
| `tests/data/diff_merge_test.cpp` account/position 部分 | `crates/tqsdk-domain/tests/diff_merge.rs` | 已补 account/position |
| `tests/archive/archive_test.cpp` history/job 路径 | `crates/tqsdk-archive/tests/native_db.rs` + 真实 TQ backfill smoke | 已覆盖 import/query/backfill |

## 剩余 fixture/网络测试的统一入口

剩余测试大量依赖 C++ fixture、boost asio、CTP SDK、DuckDB/SQLite 存量实现。没有逐条改写成 Rust 断言，而是新增 `tqsdk-cpp-compat`：

- `cargo test -p tqsdk-cpp-compat -- --nocapture`
- 自动发现 `build/tqsdk_tests`（或 `TQSDK_CPP_TESTS`）
- 先 `--gtest_list_tests` 校验测试数量（当前 444）
- 再执行除 `TqMdNetwork.*` 外的全部 legacy suite
- 失败会将 stdout/stderr 原样带回 Rust test

这样剩余 444 个 C++ 用例全部进入 `cargo test` 门禁；纯逻辑/领域测试仍按上面的矩阵原生迁移到 Rust。

## 最终约束

`tqsdk-cpp-compat` 不是永久测试方案。最终主分支只保留 CTP 相关 C++ 测试；其余测试在 Rust 行为覆盖后随 C++ 实现一起删除。详见 `docs/FINAL_CPP_BOUNDARY.md`。
