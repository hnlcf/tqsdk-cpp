# 模块实现

本文是模块级索引：每个模块的职责、关键文件、对外接口和禁止的依赖方向。
总体依赖见 [ARCHITECTURE.md](ARCHITECTURE.md)。

## 1. 领域模型 `domain/`

```text
include/tqsdk/base/domain/
  quote.h       Quote + QuoteField bitset
  order.h       Order + OrderField
  trade.h       Trade + TradeField
  position.h    Position + PositionField
  account.h     Account + AccountField
  kline.h       KlineBar / KlineStream
  enum_util.h   枚举 <-> magic_enum
  sentinel.h    kUnknownDouble / kUnknownInt
```

约定：

- `changed_fields` 是 `uint64_t` 位图；
- 非有限浮点写 JSON 时转 `null`；
- 领域对象不持有网络/线程资源。

## 2. Channel `channel/`

`Channel<T>` 是 Asio 协程队列：

- `async_send`：有界时阻塞，关闭后抛 `operation_aborted`；
- `async_receive`：返回 `optional<T>`，关闭且空时 `nullopt`；
- `try_send/post_send/post_close` 供跨线程生产者使用；
- 等待基于 `steady_timer`，不额外开线程。

有界 Channel 是背压边界；WS 客户端还另有发送队列上限。

## 3. 数据层 `data/`

### DataManager

`include/tqsdk/node/data/data_manager.h`

```text
EntityStore<Quote>    quotes
EntityStore<Order>    orders
EntityStore<Trade>    trades
EntityStore<Position> positions
Account                account
KlineRegistry          klines
```

`clear_trading()` 只清交易实体，用于交易快照重建；行情/K 线保留。
`clear_all_changes()` 在 `wait_update` 下一轮清 dirty 位。

### DiffMergeEngine

```text
src/node/data/diff_merge_engine.cpp     顶层路由
src/node/data/diff_merge_quotes.cpp
src/node/data/diff_merge_trade.cpp
src/node/data/diff_merge_positions.cpp
src/node/data/diff_merge_klines.cpp
```

职责：把 JSON diff 合并进强类型实体并设置字段 dirty 位。
订单合并会用合并前/后的实际值比较，CTP 全量重复查询不会产生假 dirty。
K 线合并始终按 `datetime` 去重/排序：TQ 的 `set_chart` 历史窗口可能分多帧、
乱序投递（曾出现 `KQ.m@DCE.m` 1d 先近端后远端），多根帧不能当作完整快照
直接替换旧 bars，否则会覆盖近端并形成中间空洞；单根乱序补丁也必须原位插入。

### KlineStore

`include/tqsdk/node/data/kline_store.h`、`src/node/data/kline_store.cpp`

- SQLite 持久化；
- 独立异步 writer；
- 每序列最多 `max_bars`；
- node 启动时 hydrate 到本地 KlineStream；
- 不是 core strand 上的阻塞调用。

## 4. 网关 `gateway/`

### 接口

```text
include/tqsdk/base/gateway/market_data_gateway.h
include/tqsdk/base/gateway/trading_gateway.h
```

`TradingGateway` 关键方法：

```text
start/stop
insert_order/cancel_order
snapshot
event_output
snapshot_ready
requires_initial_trade_snapshot
needs_shfe_price_normalization
session_phase
```

### Tq MD

`adapters/tq/tq_md_gateway.*`、`tq_md_protocol.*`

- WebSocket 行情；
- 处理订阅引用、diff/Kline；
- 断线重连。

### CTP

```text
gateway/ctp/
  ctp_config.h          连接参数
  ctp_task_queue.*      CTP 回调线程 -> Asio
  ctp_spi_impl.*        Trader/Md SPI
  ctp_md_gateway.*
  ctp_td_gateway.*      生命周期/回调桥接
  ctp_td_orders.cpp     订单映射/持久化/报撤
  ctp_td_queries.cpp    查询结果合并/对账/快照
  ctp_query_pipeline.*  查询队列/generation/watchdog/retry/restart
  ctp_order_store.*     有界持久化订单
  ctp_convert.h         CTP 字段 -> JSON/领域转换
```

CTP 回调线程不执行业务；查询有 watchdog/generation，迟到响应会被丢弃。

### Sim

`adapters/sim/sim_td_gateway.*`：本地撮合，支持部分成交/账户/持仓，
用于回测和 e2e。

### Mock

`adapters/mock/*`：测试用行情/网关注入。

## 5. IPC `ipc/`

```text
frame.h                帧头/长度/编码
protocol.h             各 FrameType 的 body 类型
codec.h                JSON / MessagePack 编码抽象
ipc_session.*          握手/心跳/seq/路由
ipc_client.*           node -> gw 客户端
gateway_server.*       生命周期
gateway_server_pumps.* md/td 上行泵
gateway_server_control.* 订阅/命令/Resume/Service 路由
gateway_service.*      GatewayServiceRegistry + IGatewayService
remote_md_gateway.*    MarketDataGateway 远程代理
remote_td_gateway.*    TradingGateway 远程代理
gateway_subscription_book.h 连接级订阅引用账本
command_ack_cache.h     Command 幂等缓存
event_bus.h            多 node 扇出
stream_seq.h            seq/replay
node/auth/remote_auth_service.* node 侧 TqAuth 只读 IPC 代理
gateway/gateway_host.*     顶层 GatewayHost(md/td + services)
gateway/tq_auth_service.*  gw 侧 TqAuth worker 服务
```

`GatewaySubscriptionBook` 让 quote/K 线共享 symbol 引用计数，且显式 subscribe
幂等；`CommandAckCache` 防止 ACK 超时重发导致重复报单。

## 6. TqApi `src/node/api/`

```text
tq_api.cpp         生命周期、md_loop/td_loop、wait_update、订阅、K线
tq_api_order.cpp   本地占位订单、价格归一化、insert/cancel ack 处理
include/tqsdk/node/api/tqapi.h
```

TqApi 是唯一门面：

- `start/close`
- `wait_update`
- `get_quote/get_order/get_account`
- `get_kline_serial`
- `subscribe_quotes/subscribe_kline/release`
- `insert_order/cancel_order`
- `readiness_json/metrics_json`

## 7. Serve `serve/`

```text
router.h               类型化路径/Query/Body 路由
http_server.*          accept/session/dispatch
account_router.*       ?account= 解析、默认账户、AccountScope
web hooks/*            布局拖动、WASM 指标运行时
http_routes*.cpp       REST 路由表（catalog/market/trading/task-risk）
ws_protocol.h          WS 强类型消息
ws_stream.*            WebSocketHub：连接/订阅/push_loop
ws_entity_filter.*     客户端快照裁剪/topic 过滤/实体去重
snapshot_service.*     交易快照投影（HTTP/WS 共用）
json_convert.*         领域 -> JSON
```

数据访问在 core strand；socket I/O 在连接 strand。WS 默认只推行情，
交易 topics 必须显式订阅；未变化实体不会重复广播。

## 8. 交易日/静态数据

```text
instrument/instrument_catalog.*   symbol.json/latest.json 加载与刷新
trading/trading_calendar.h        phase/night/holiday 规则
trading/holiday_calendar.*        节假日 URL、缓存、后台刷新
trading/order_normalizer.h        SHFE 市价/对价 -> 限价
util/http_download.*              低频同步 HTTP(S) GET
```

## 9. 配置 `config/`

`src/config/config_parser.cpp`、`src/node/config/node_engine_factory.cpp`：

- `include/tqsdk/config/common.h` 定义共享 `IpcConfig` / `EngineConfig`；
- `gateway_model.h` 定义 `GatewayConfig`（含 CTP/TqAuth）；
- `node_model.h` 定义 `NodeConfig` / `ServeConfig` / `CacheConfig`；
- `model.h` 保留兼容聚合；
- `config_parser` 负责 TOML 解析、include 合并、IPC 组解析；`node_engine_factory` 负责远程/本地 TqApi 构造；
- 选择网关 kind 并构造本地/远程 TqApi。

配置文件入口：

```text
config/gw.toml
config/node.toml
config/live.local.env.example
```

## 10. 应用入口

```text
apps/gw_main.cpp       启动真实网关 + IPC server
apps/node_main.cpp     Remote 网关 + TqApi + serve + catalog/cache
```

## 11. TQSDK Board `board/apps/web/`

```text
board/apps/web/src/api/client.ts            REST/WS、重连、订阅
board/apps/web/src/chart/                  K线、分时、指标
board/apps/web/src/components/             自选/下单/盘口/分笔/交易表/顶栏
board/apps/web/src/pages/                  期货列表、期权链
board/apps/web/src/indicators/             WASM manifest/ABI + KDJ/CCI/OBV/VWAP
board/apps/web/src/lib/                    localStorage、格式化
```

详见 [board/docs/FRONTEND.md](../board/docs/FRONTEND.md)。Qt UI 代码已删除。

## 12. 依赖规则速查

| 模块 | 可以依赖 | 禁止依赖 |
|---|---|---|
| domain | pch/types | gateway/serve/ipc |
| channel | Asio | 业务模块 |
| gateway | base/adapters/ipc | node/serve/UI |
| data | domain/channel | HTTP/UI |
| ipc | base/protocol | UI |
| node | base/adapters/ipc/data | gateway host/UI |
| serve | node/data | UI |
| board | 仅 REST/WS | C++ 组件库 |

## 13. 测试对应

```text
tests/channel/       Channel 语义
tests/data/          DataManager/DiffMerge/KlineStore
tests/ipc/           帧/会话/重连/replay/幂等/订阅账本
tests/gateway/       TQ 协议、CTP 映射、故障注入
tests/serve/         router/REST/WS/filter/snapshot/readiness
tests/e2e/           Sim/Mock 全链路
board/apps/web/src/**/*.test.ts  指标/session 单测
```


## 14. 账户上下文与交易服务

- `AccountContext` 绑定账户 id、`TqApi`、`DataManager` 和账户级快照；
  `MultiAccountManager` 以 context 为生命周期单元；
- `TqTradingService` 从 `TqApi` 门面中抽出订单、预检、全撤/平仓/移仓/反手；
  `TqApi` 保留公开转发，避免路由层直接依赖交易实现；
- `TqApi` 的行情消费/生命周期已拆到 `MarketDataSession`，门面只保留转发、交易和 wait_update 协调。

### MarketDataSession

`include/tqsdk/node/data/market_data_session.h`、`src/node/data/market_data_session.cpp`

- 拥有 `MarketDataGateway`、行情消费协程、Quote/Kline/Tick 的订阅状态；
- 负责 diff 合并、tick 固化、tick fanout、K 线 SQLite 缓存注入和远端补页；
- `HistoryRouter` 由 session 持有，`TqApi::kline_history` 真正走
  archive-first/fallback/熔断，而不是绕过 router 直接访问 md；
- `TqApi` 只保留公开门面、交易编排、`wait_update` 协调和 readiness/metrics 汇总。

### HistoryRouter

`include/tqsdk/node/data/history_router.h`、`src/node/data/history_router.cpp`

- 只处理历史 K 线，不参与实时订阅；
- archive-first，未覆盖时显式回退 remote gw/TQ；
- 通过 `HistoryProvider` 抽象 archive 和 live history；
- 指标包含 archive hits/misses/fallbacks。

### ArchiveTickSink

`include/tqsdk/node/data/archive_tick_sink.h`、`src/node/data/archive_tick_sink.cpp`

- TqApi tick sink 的批量 HTTP 实现；
- 有界内存队列 + 独立发送线程，不阻塞 core strand；
- `POST /v1/ticks/ingest` 写入 archive Parquet；
- 提供 sent/dropped/errors/batches/queued 指标。

### 公共基础设施（本轮新增）

- `include/tqsdk/base/db/sqlite.h`：node KlineStore/TickStore 与 archive JobStore 共用的 SQLite RAII 入口，并提供 `open_with_schema()`；
- `include/tqsdk/base/util/clock.h`：node 内 KlineStore/TickStore/HistoryRouter 共用的纳秒时钟；
- `include/tqsdk/archive/archive_http_client.h`：CLI/TickSink 共用 HTTP JSON 客户端；
- `include/tqsdk/adapters/tq/tq_endpoint.h`：archive 长历史与 gw 实时连接共享 TQ endpoint 配置；
- `include/tqsdk/node/data/tick_fanout.h`：TqApi 多 tick sink fanout 服务。

### archive tick writer

- `src/archive/archive_tick_writer.h`：有界队列、后台 flush、文件轮转、idempotency LRU、compact；
- `src/archive/archive_tick_socket.h`：本地 UDS JSON tick ingest；
- `src/archive/archive_service_registry.h`：`/v1/services` 统一注册表。

### HistoryRouter 容错（本轮新增）

- archive 连续失败达到阈值后短时熔断，冷却后自动半开；
- 最近页 TTL 缓存，命中不重复请求；
- 指标：archive_failures/circuit_opens/circuit_skips/cache_hits；
- 回退仍显式经 remote gw history，不把实时流当历史。

### TqApi 拆分进度

- 行情消费、订阅、tick 固化、K 线缓存已拆到 `MarketDataSession`；
- history 已拆为 `HistoryRouter`，并已接入 `TqApi::kline_history`；
- 交易已拆为 `TqTradingService`；
- tick sink 由 `TickFanout` 管理，`TqApi` 仅转发；
- 后续不再把 market-data 状态塞回 `TqApi`，新增行情能力应先扩展 `MarketDataSession`。

### Archive HTTP client 复用边界

- CLI 和 node TickSink 使用同步 `ArchiveHttpClient`；
- HistoryProvider 的 archive adapter 保留异步 Beast 客户端，避免阻塞 node io_context；
- 三处共享 endpoint/Token 语义和错误 JSON 约定，但不强行把异步 IO 改成同步实现。
