# Rust 迁移 Phase 0：契约冻结与差分基础设施

> 状态：Phase 0 实现完成，等待验收。
> 基线：`main@7b75da12ee8ca599de87e219e5c9769b10f7c401` / `v0.5.1`。
> 方案已批准：保留 gw/node/archive 进程边界，按 Phase 0-4 渐进迁移；
> Phase 0 不改变任何运行行为，不开始 CTP Rust 化。

## 1. 目标与非目标

Phase 0 只做四件事：

1. 把现有 C++ 后端的 REST/WS/IPC/config/DB 行为固化成机器可读清册；
2. 用 C++ 捕获工具生成确定性的 golden corpus；
3. 提供 Rust 侧差分测试骨架，使 Phase 1 之后的 Rust 实现可以逐项对比；
4. 把以上检查接入 CTest，防止“实现改了、契约记录没改”。

明确不做：

- 不新增/修改/删除任何 REST 路由、WS 消息、IPC 帧、config key、SQL 列；
- 不改 `src/`、`include/`、`apps/` 的运行逻辑；
- 不改 f64/NaN 数值模型；
- 不把 `serde_json::Value` 引入未来 Rust node 的核心数据模型；
- 不合并 gw/node/archive 进程；
- 不开始 CTP Rust 化或 C++ shim。
- 不提交、覆盖或回滚用户的本地修改：
  `config/archive.toml`、`config/node.toml`、`scripts/run_live.sh`。

## 2. 交付物

### 2.1 契约清册

```text
contracts/inventory/
├── manifest.json          基线 commit/tag、surface 计数、冻结规则、变更流程
├── rest_node.json         55 条 node REST 路由 + 状态码/请求/响应形状/账户作用域
├── rest_archive.json      17 条 archive 路由/监听器
├── ws.json                3 个客户端 + 7 个服务端消息、topics、背压
├── ipc.json               21 个 FrameType、body、4 个 service、payload shape
├── config.json            gw/node/archive key、默认值、约束、include
├── db.json                5 个 schema 文件、表/列/索引/单写者
└── serialization.json     NaN/null、时间戳、ID、枚举、changed_fields
```

### 2.2 golden corpus

```text
contracts/golden/
├── manifest.json
├── ipc/frames.jsonl          25 个 canonical body × JSON/MessagePack = 50 条
├── ws/messages.jsonl         3 client + 7 server + msgpack welcome = 11 条
├── ws/parse_errors.jsonl     8 条 malformed input（advisory）
├── ws/live_quote_flow.jsonl  welcome/subscribed/snapshot/injected diff
└── rest/http.jsonl           45 条 in-process REST 用例
```

### 2.3 工具

```text
tools/contract_capture/
├── main.cpp           CLI：--out / --check / --only
├── common.h/.cpp      shape、volatile mask、JSONL、原子写、coroutine runner
├── ipc_capture.*      JSON/MessagePack 双编码 + 往返解码
├── ws_capture.*       强类型消息、解析错误、真实 WS 流程
└── rest_capture.*     MockMd + SimTd + HttpServer 的确定性 REST 流程

tools/contract_inventory/
└── check_contracts.py 源码与清册逐项对账

rust/
├── Cargo.toml / Cargo.lock
├── README.md
├── crates/tqsdk-contract/        typed manifest/corpus、normalize、shape、diff
└── crates/tqsdk-contract-diff/   check / self-test / diff CLI

scripts/contract_check.sh         本地一键门禁
docs/CONTRACTS.md                 人工可读契约摘要
docs/RUST_MIGRATION_PHASE0.md     本文
contracts/README.md               corpus 使用与变更流程
```

### 2.4 构建接线

- `CMakeLists.txt` 新增 `TQSDK_BUILD_CONTRACT_TOOLS`（默认跟随
  `TQSDK_BUILD_TESTS`）和 `tqsdk-contract-capture`；不安装、不进入
  gw/node/archive 运行路径。
- CTest 新增：
  - `ContractInventory`：运行 Python 清册检查；
  - `ContractGolden`：运行捕获工具 `--check`，重放并逐字节对比 corpus。
- 未修改 `.github/workflows/`；CI 接入可作为 Phase 0.1 的一行 job 添加。

## 3. 契约清册设计

### 3.1 为什么不是“再写一份 Markdown”

Markdown 无法稳定对账。清册采用 JSON，字段级真值可被 Python/Rust 读取：

- 每个 REST/archive 路由有稳定 id、method/path、handler、请求类型、状态码、
  响应顶层形状、账户作用域、副作用/golden 引用；
- IPC 记录帧头、类型码、body 字段、service 方法与返回字段；
- WS 记录 discriminator、字段、默认值、topic 语义与解析错误；
- config 记录 key 路径、类型、默认值、约束；
- DB 记录 schema 文件、表、列、主键、索引；
- serialization 记录 NaN/null、时间戳、ID、枚举拼写、位图字段。

### 3.2 源码对账

`tools/contract_inventory/check_contracts.py` 当前 11 项检查：

- `HttpServer::setup_routes()` 的 55 个 method/path 与清册完全一致；
- `FrameType` 的 21 个名称/数值完全一致；
- WS 10 个消息 struct/discriminator 在 `ws_protocol.h` 中存在；
- 5 个 `sql/**/schema.sql` 文件和全部 `CREATE TABLE` 被覆盖；
- gw/node/archive 的 config 叶 key 在 parser 中存在；
- 17 个 domain enum 的拼写与 `types.h`/IPC 头一致；
- manifest surface 计数与清册实际条目一致；
- golden manifest 引用的文件存在。

新增路由/帧/表/key 而不同步清册，`ContractInventory` 直接失败。

## 4. C++ golden capture harness

### 4.1 设计取舍

Phase 0 的捕获在**同一测试进程内**完成：

- IPC：直接构造强类型 body，走真实 `encode_body/decode_body`；
- WS：直接走 `serialize_ws_message/parse_ws_*`，再加一条真实 WebSocket
  `welcome -> subscribe -> snapshot -> inject -> diff` 流程；
- REST：真实 `HttpServer` + `MockMdGateway` + `SimTdGateway`，监听
  127.0.0.1:0，使用真实 HTTP 客户端请求。

这样做的原因：

- 不依赖真实网关/CTP/行情，CI 可离线、可重复；
- 仍经过生产代码的序列化、路由、账户、WS、DataManager/DiffMerge 路径；
- 不引入新的测试专用生产入口。

Phase 1 会在**进程级**再补一层双跑：真实 `tqsdk-gw` + 现有 C++ `tqsdk-node`
与 Rust 只读 node 并行，抓 REST/WS/IPC 帧。Phase 0 的 in-process corpus 是
第一层基线，不是唯一一层。

### 4.2 确定性策略

- 固定输入：报价、K 线、订单、时间戳、账户/任务 id 全部来自常量；
- 临时端口：`listen("127.0.0.1", 0)`，端口不进入 corpus；
- 易变字段：`volatile_paths`（如 `timestamp_ns`、`process.pid`）在写盘前
  替换为固定值；diff 两侧再次 mask；
- 易变响应：`/metrics`、`/trading-status` 使用 `compare=shape`，只保留
  key/类型/数组长度；
- 错误文本：只保留在 `advisory` 用例；错误状态码和 JSON 形状仍冻结；
- 环境隔离：捕获前 unset `TQSDK_TRANSFER_MAX_AMOUNT`、
  `TQSDK_TRANSFER_DAILY_LIMIT`，避免开发者 shell 影响 `/transfer/limits`；
- 捕获工具提供 `--check`：重新生成到内存并逐字节对比，不写文件。

### 4.3 记录格式

每个 JSONL 记录包含：

```json
{
  "case_id": "ipc.command_insert_unknown_price.msgpack",
  "kind": "ipc",
  "compare": "exact",
  "volatile_paths": [],
  "frame_type": "Command",
  "frame_type_code": 7,
  "encoding": "msgpack",
  "header_hex": "000000de0701",
  "payload_len": 220,
  "payload_hex": "...",
  "decoded": {"...": "..."},
  "assertions": {"limit_price_nonfinite": true}
}
```

- `header_hex` 冻结 `[length][type][encoding]`；
- `payload_hex` 冻结实际 wire 字节；
- `decoded` 便于 Rust 逐字段定位；
- `assertions` 记录无法从 JSON 直接看出的语义（如 NaN 回合）。

### 4.4 当前覆盖

| 用例组 | 覆盖 |
|---|---|
| IPC | Hello/Ack、Subscribe/Ack/release、Resume/Ack、行情/K线推送、交易推送/快照、Insert/Cancel/CommandAck、GatewayEvent、Heartbeat/Ack、Goodbye、ServiceRequest/Response、4 个保留帧 |
| 数值边界 | NaN 市价单 `limit_price=null`，往返解码仍非有限 |
| WS 序列化 | 全部 10 个消息 + msgpack welcome |
| WS 解析错误 | 非法 JSON、缺 op/type、类型错误、未知 op/type |
| WS 实时流 | subscribe 单合约 -> snapshot -> 注入 quote diff -> 增量 diff |
| REST | health/readiness、accounts、quote/quotes/ticks、账户/委托/成交/持仓/组合、缓存状态、tasks/algo/risk、trading-status、holiday、catalog/option 未加载、settlement 不支持、传输限额、未知路由、请求体错误、pre-insert、risk/task 就地变更、cancel-all、flatten |
| 归档 | 路由与 schema 已清册；运行时 golden 延后 |

### 4.5 明确延后

- catalog 已加载时的 `/catalog/instruments|option-chain|option/analytics` 数值；
- 真实 CTP 回调顺序、结算单/银期转账成功 payload；
- archive DuckDB 查询结果和 job 生命周期；
- 每个 shipped config 的规范化解析输出；
- 慢消费者/背压时序类用例。

这些都不阻塞 Phase 1 只读 node；Phase 1 的进程级双跑会优先补齐 catalog 与
配置解析。

## 5. Rust 差分测试骨架

### 5.1 分层

```text
tqsdk-contract
  ├─ Inventory / Corpus 加载
  ├─ Baseline/GoldenCase/Surface 等 typed manifest
  ├─ REST/IPC/WS/config/DB/serialization typed 视图
  ├─ normalize：volatile mask + shape_of
  └─ diff_corpora：case_id 对齐 + path 级差异

tqsdk-contract-diff
  ├─ check     加载并自检 corpus
  ├─ self-test corpus 对自身差分必须为空
  └─ diff      baseline vs candidate，exit 0/1/2
```

### 5.2 `serde_json::Value` 边界

- 允许：inventory/corpus 这种“开放 schema 的测试数据”；
- 允许：`MarketDataPushBody.data` 这类协议本身定义为 opaque JSON 的字段；
- 不允许：未来 Rust node 的 Quote/Order/Trade/Position/Account/Kline 核心
  类型使用 `Value`；必须用 typed struct/enum，并在边界一次性反序列化。

### 5.3 差分语义

- case 按 `case_id` 对齐；缺少/多出 case 直接失败；
- `file`、`compare` 不一致直接失败；
- `exact`：JSON 结构/值/类型完全一致（对象 key 顺序无关）；
- `shape`：capture 端已投影；按存储值精确比较；
- `advisory`：记录差异但不失败；
- 易变字段两侧 mask 后再比；
- 数组长度差异单独报告，同时比较公共前缀元素；
- 差异输出带 JSON path、baseline 值和 candidate 值。

### 5.4 Rust 骨架测试

- corpus 加载、self-diff 为空；
- 清册计数/surface 校验；
- pre-insert 单元素数组怪点；
- NaN 价格 null + 非有限断言；
- WS live 4 帧；
- volatile mask（含嵌套字段回退）；
- shape 投影与 C++ 一致；
- 缺失 corpus 返回 typed error；
- CLI `check`/`self-test`/`diff` 的退出码与差异检测。

当前 Rust 测试：9 个库测试 + 4 个 CLI 测试；clippy `-D warnings` 通过。

## 6. Phase 0 文件清单

### 新增

```text
contracts/README.md
contracts/inventory/manifest.json
contracts/inventory/rest_node.json
contracts/inventory/rest_archive.json
contracts/inventory/ws.json
contracts/inventory/ipc.json
contracts/inventory/config.json
contracts/inventory/db.json
contracts/inventory/serialization.json
contracts/golden/manifest.json
contracts/golden/ipc/frames.jsonl
contracts/golden/ws/messages.jsonl
contracts/golden/ws/parse_errors.jsonl
contracts/golden/ws/live_quote_flow.jsonl
contracts/golden/rest/http.jsonl
tools/contract_capture/main.cpp
tools/contract_capture/common.h
tools/contract_capture/common.cpp
tools/contract_capture/ipc_capture.h
tools/contract_capture/ipc_capture.cpp
tools/contract_capture/ws_capture.h
tools/contract_capture/ws_capture.cpp
tools/contract_capture/rest_capture.h
tools/contract_capture/rest_capture.cpp
tools/contract_inventory/check_contracts.py
rust/Cargo.toml
rust/Cargo.lock
rust/README.md
rust/crates/tqsdk-contract/Cargo.toml
rust/crates/tqsdk-contract/src/lib.rs
rust/crates/tqsdk-contract/tests/golden_corpus.rs
rust/crates/tqsdk-contract-diff/Cargo.toml
rust/crates/tqsdk-contract-diff/src/main.rs
rust/crates/tqsdk-contract-diff/tests/cli.rs
docs/CONTRACTS.md
docs/RUST_MIGRATION_PHASE0.md
scripts/contract_check.sh
```

### 修改

```text
CMakeLists.txt   + TQSDK_BUILD_CONTRACT_TOOLS target
                 + ContractInventory / ContractGolden CTest
docs/README.md   + Phase 0/契约清册索引项
```

### 明确未修改

```text
src/**
include/**
apps/**
config/archive.toml      （用户本地修改，禁止提交/覆盖）
config/node.toml         （用户本地修改，禁止提交/覆盖）
scripts/run_live.sh      （用户本地修改，禁止提交/覆盖）
.github/workflows/**
```

## 7. 验证与验收

### 7.1 本地命令

```bash
cmake --build build --target tqsdk-contract-capture
python3 tools/contract_inventory/check_contracts.py
./build/tqsdk-contract-capture --check --out contracts/golden
ctest --test-dir build -R 'ContractInventory|ContractGolden' --output-on-failure
cargo test --offline --manifest-path rust/Cargo.toml
cargo clippy --offline --manifest-path rust/Cargo.toml --all-targets -- -D warnings
cargo run --offline --manifest-path rust/Cargo.toml \
  -p tqsdk-contract-diff -- self-test --corpus contracts/golden
```

或：

```bash
./scripts/contract_check.sh
```

### 7.2 Phase 0 退出标准

- [x] 5 个指定文档已读并据此建立清册；
- [x] 清册覆盖 REST/WS/IPC/config/DB/serialization；
- [x] 源码对账 11 项通过；
- [x] C++ 捕获工具可重复生成 corpus，`--check` 稳定通过；
- [x] Rust 骨架可加载 corpus、self-diff 为空、CLI 可检测差异；
- [x] CTest 接入 `ContractInventory`、`ContractGolden`；
- [x] 未修改运行时代码、wire 契约、config 或 DB schema；
- [x] 三个用户本地修改文件未被触碰；
- [x] 明确记录 v0.5.1 行为怪点，不“顺手修正”。

### 7.3 本机验证结果（2026-12-13）

- `ContractInventory` / `ContractGolden`：通过（各 0.05s / 0.13s）。
- CTest 当前 455 项：453 通过 + 2 个 TqMdNetwork 环境跳过；
  PythonTests 在预加载 ASan runtime 后 21/21 通过。未预加载时
  `libtqsdk_base.so` 缺 `__asan_option_detect_stack_use_after_return`，
  这是 ASan 调用约定问题，不是 Phase 0 代码失败。
- Rust：9 个库测试 + 4 个 CLI 测试通过；`cargo fmt --check`、
  `cargo clippy --all-targets -- -D warnings` 通过。
- Rust self-test：115 cases compared，0 hard difference。
- 全量 `cmake --build build -j2` 通过。

### 7.4 Phase 1 入口条件

Phase 1 开始前必须：

1. 用 `v0.5.1` 产物和本 corpus 再跑一次 clean checkout；
2. 把 Phase 0 的 CTest 接入 CI 的 `cpp`/`python` job；
3. 为 Rust 只读 node 增加进程级捕获：
   - 同一份 `gw.toml/node.toml`；
   - 现有 C++ gw + C++ node 作为 baseline；
   - Rust node 只读连接同一 C++ gw；
   - REST/WS/IPC 三层 corpus 逐项 diff；
4. 不在 Phase 1 改 f64/NaN、CTP、archive。

## 8. 风险与缓解

| 风险 | 缓解 |
|---|---|
| 捕获工具变成第二套实现 | 只调用生产 codec/router/gateway；不复制业务逻辑 |
| golden 过度依赖易变字段 | `shape`/`volatile_paths`/环境隔离/两次 `--check` |
| 清册与代码漂移 | `ContractInventory` 每次 CTest 对账 |
| Rust 侧过早抽象 | 明确 Value 边界；Phase 0 只做 tooling |
| 误改 wire 行为 | 路由/帧/WS/config/DB 清册 + corpus 双重门禁 |
| 本地用户修改被误提交 | 文件清单显式排除；最终 `git status` 复核 |
| 只测 in-process 路径 | Phase 1 补进程级双跑，不把 Phase 0 corpus 当唯一证据 |

## 9. Phase 0.1 待办（不阻塞 Phase 1）

- 把 `ContractInventory`/`ContractGolden` 加入 GitHub Actions；
- catalog 真实加载 fixture + option-chain/analytics golden；
- config parse-output golden（gw/node/archive 各一组 fixture）；
- archive `/v1/klines|coverage|jobs` 的临时 DuckDB golden；
- IPC 进程级帧捕获与 replay/resume 场景；
- CTP callback 顺序与 GB18030 结算单回归的 corpus 化。
