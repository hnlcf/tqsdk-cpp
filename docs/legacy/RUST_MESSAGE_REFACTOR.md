# Rust 消息数据与类型重构方案

## 1. 约束

- 不改变 REST/WS/IPC wire 契约。
- 第一阶段不改变 f64/NaN 数值模型：非有限 double 仍编码为 JSON `null`，未知可选价格仍为 `kUnknownDouble`。
- `serde_json::Value` 只允许出现在边界：HTTP/WS/IPC 编解码、DuckDB JSON 输出、第三方协议未知字段。
- 业务 actor、hub、TradingState、订阅簿内部不接收 `Value` 作为主数据模型。
- 每个阶段可双跑、可回滚，先用 golden fixture 锁定输出。

## 2. 当前问题

已经出现的字符串派发点：

- TQ：`value.get("aid").and_then(Value::as_str) == Some("rtn_data")`
- CTP shim：`value.get("type")...`、`kind == "diff"` / `"snapshot"`
- WS 订阅 topic：`topic == "account"` / `"orders"` / `"trades"` / `"positions"`
- node runtime 事件：`kind == "Disconnected"` / `"Error"`
- 交易价格类型、方向、开平已经有 enum，但仍存在字符串化的 `exchange` 判断。

已经存在的结构化基础：

- `tqsdk-ipc::protocol` 的 CommandBody/InsertOrderBody/CommandAckBody 等。
- `tqsdk-domain::TradingState` 已经是结构化的账户/订单/成交/持仓状态。
- `tqsdk-domain::scalar` 已明确 NaN 规则。

## 3. 目标分层

```text
wire (serde structs/enums)
        │  decode once
        ▼
adapter event enum       tq_protocol::TqMessage / ctp::CtpEvent
        │
        ▼
typed domain patch       MarketDataPatch / TradePatch
        │
        ▼
actor state              QuoteBook / KlineStore / TradingState
        │
        ├── encoded to JSON only when leaving the process boundary
        └── encoded to MessagePack only by tqsdk-ipc
```

### 3.1 TQ 协议

已完成第一刀：

```rust
#[derive(Deserialize)]
#[serde(tag = "aid")]
pub enum TqMessage {
    #[serde(rename = "rtn_data")]
    RtnData { data: Vec<Value> },
    #[serde(rename = "rsp_login")]
    RspLogin { code: i64, msg: String },
    #[serde(rename = "rtn_brokers")]
    RtnBrokers { brokers: Value },
    #[serde(other)]
    Unknown,
}
```

后续把 `RtnData.data` 从 `Vec<Value>` 继续拆成：

```rust
pub struct TqRtnData {
    pub quotes: BTreeMap<InstrumentId, QuotePatch>,
    pub klines: BTreeMap<InstrumentId, BTreeMap<i64, TqKlineBucket>>,
    pub charts: BTreeMap<ChartId, ChartState>,
    pub account: Option<TqAccountPatch>,
}
```

TQ 的未知/扩展字段只在 `QuotePatch` 上保留 `extra: BTreeMap<String, Value>`，不把整个 quote 作为 `Value` 传递。

### 3.2 CTP shim 协议

已完成第一刀：`CtpEvent` 为 `#[serde(tag = "type")]` 枚举，事件类型 `CtpEventKind` 也是枚举。

后续把 `data: Value` 拆成：

```rust
pub enum CtpEvent {
    Md { patch: MarketDataPatch },
    Td { patch: TradePatch },
    Ack { rid: OrderId, ack: CommandAckBody },
    Snapshot { snapshot: TradeSnapshot, ready: bool },
    Service { rid: u64, result: TradingServiceResult },
    Error { message: String },
}
```

### 3.3 行情 patch

```rust
pub struct MarketDataPatch {
    pub quotes: BTreeMap<InstrumentId, QuotePatch>,
    pub klines: BTreeMap<KlineKey, KlinePatch>,
}

pub struct QuotePatch {
    pub datetime: Option<Datetime>,
    pub last_price: Option<f64>,
    pub bid_price: [Option<f64>; 5],
    pub ask_price: [Option<f64>; 5],
    pub bid_volume: [Option<u64>; 5],
    pub ask_volume: [Option<u64>; 5],
    pub extra: BTreeMap<String, Value>,
}

pub struct KlinePatch {
    pub bars: Vec<KlineBar>,
    pub reset: bool,
}
```

### 3.4 交易 patch

```rust
pub struct TradePatch {
    pub accounts: BTreeMap<AccountKey, AccountPatch>,
    pub orders: BTreeMap<OrderKey, OrderPatch>,
    pub trades: BTreeMap<TradeKey, TradePatchRow>,
    pub positions: BTreeMap<PositionKey, PositionPatch>,
}
```

`TradingState` 继续作为唯一合并点；adapter 不再直接拼 `json!({"trade": ...})`，而是构造 `TradePatch`，只有 hub 推送给 IPC 时才 `serde_json::to_value`。

### 3.5 WS topic / node event

```rust
#[derive(Deserialize, PartialEq, Eq, Hash)]
#[serde(rename_all = "snake_case")]
pub enum WsTopic { Quote, Kline, Account, Orders, Trades, Positions, ... }

#[derive(Deserialize)]
#[serde(tag = "kind")]
pub enum NodeEvent { Disconnected, Error { message: String } }
```

## 4. 迁移顺序

### Stage A：协议 envelope（低风险）

- TQ `aid` → `TqMessage`（已完成）。
- CTP shim `type/kind` → `CtpEvent`（已完成）。
- WS topic → `WsTopic`。
- node runtime 事件 → `NodeEvent`。
- 保留内部 `Value` 转换，只删除字符串判等。

### Stage B：行情 typed patch

- 新增 `MarketDataPatch` / `QuotePatch` / `KlinePatch`。
- `md.rs` 的 TQ normalize 输出 typed patch。
- `server.rs`、`hub.rs` 的 market 通道改为 `MarketDataPatch`。
- `ws.rs` 推送时一次性编码为 JSON/MessagePack。
- 加 golden fixture：同一 TQ frame 的 typed patch 编码必须和现有 JSON 完全一致。

### Stage C：交易 typed patch

- 新增 `TradePatch`。
- Sim/TQ/CTP adapter 不再拼 `{"trade":...}`。
- `TradingState::apply_patch` 替代 `apply_diff(Value)`。
- `TradingState` 的 account/order/trade/position 已结构化，补全 patch 的增量语义。

### Stage D：IPC 与 REST 边界

- IPC frame body 已经 typed，继续把 `Value` 限制在 `MarketDataPush`/`TradePush` 的 payload。
- REST/WS 请求体使用 typed request，不再 `json_payload` 后手工取值。
- `serde_json::Value` 只作为 `Frame`/`Json<Value>`/DuckDB 结果存在。

## 5. 类型规则

1. 新增协议消息必须先加 enum/struct，不允许先写字符串常量分支。
2. 内部 fn 参数禁止 `&Value`；只允许 `&MarketDataPatch`、`&TradePatch`、具体 request 类型。
3. 未知协议字段只在 adapter 的 `extra` 字段保留；业务层不读取 `extra`。
4. 枚举的 wire 名称统一用 `#[serde(rename_all = "...")]` 或显式 `rename`，不在代码里 `match "..."`。
5. NaN/null 转换集中在 `tqsdk-domain::scalar` 或 `to_wire` 函数。

## 6. 测试与验收

- 每个 Stage 先加 golden JSON fixture，保证 typed ↔ wire 双向一致。
- 使用 `serde_json::from_value` 的 round-trip 测试覆盖未知 aid/type、缺省字段、null 价格。
- 用 `cargo clippy -D warnings` 检查 `Value` 出现在非边界模块。
- 双跑：同一 C++ fixture / Rust gateway 对比 REST/WS/IPC 输出。
- C++ 测试迁移按 `docs/CPP_TEST_MIGRATION.md` 的矩阵逐批搬。

## 7. 回滚

- Stage A 只改 adapter 内部分派，wire 不变，可直接回滚。
- Stage B/C 通过 feature/commit 分阶段；保留 JSON 编码函数作为对照实现，golden 不通过则回滚该阶段。
- 不改 schema、不改 IPC frame type、不改 REST/WS 字段名。

## 8. 实施状态（持续更新）

- [x] TQ 请求侧 `TqRequest`：subscribe_quote / peek_message / set_chart / req_login / confirm_settlement / insert_order / cancel_order
- [x] TQ 响应侧 `TqMessage`：rtn_data / rsp_login / rtn_brokers / rsp_quotes / notify / unknown
- [x] CTP shim `CtpEvent` / `CtpEventKind`
- [x] `MarketDataPatch` / `QuotePatch` / `KlinePatch`
- [x] `TradePatch` / `UserPatch` / `FieldPatch`
- [x] gateway 适配器发布 typed patch
- [x] node 在 IPC 边界一次转换，serve actor 内部接收 typed patch
- [x] `TradingState::apply_trade_patch` / `MarketState::apply_market_patch`
- [ ] WS topic 全量 enum 化
- [ ] node GatewayEvent 全量 enum 化
- [ ] 彻底删除 `HubEvent` 的 JSON 帧缓存（当前 replay 仍以 wire JSON 存储）
