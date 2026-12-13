# 后端契约清册（Phase 0）

> 基线：`main@7b75da12ee8ca599de87e219e5c9769b10f7c401` / `v0.5.1`
> 机器可读清册：[`contracts/inventory/`](../contracts/inventory/)
> 确定性 corpus：[`contracts/golden/`](../contracts/golden/)
> Phase 0 设计：[RUST_MIGRATION_PHASE0.md](RUST_MIGRATION_PHASE0.md)

本文是人工索引；字段级真值在 JSON 清册中。任何 Rust 实现都必须以
`contracts/` 为准，不得以“看起来更合理”为由改 wire 行为。

## 1. 冻结范围

| 维度 | 冻结内容 | 真值文件 |
|---|---|---|
| IPC | 帧头、21 个 FrameType、body 字段、seq/epoch/resume、命令幂等、4 个 service | `ipc.json` |
| node REST | 55 条路由、状态码、请求类型、响应顶层形状、账户作用域 | `rest_node.json` |
| archive REST | 17 条路由/监听器、错误形状、job/service 控制面 | `rest_archive.json` |
| WS | `/stream`、3 个客户端消息、7 个服务端消息、topics/backpressure | `ws.json` |
| config | gw/node/archive 的 key、默认值、约束、include 语义 | `config.json` |
| DB | 5 个 schema 文件、表/列/主键/索引、单写者边界 | `db.json` |
| 序列化 | f64/NaN、null、时间戳、ID、枚举拼写、changed_fields | `serialization.json` |

清册守护：

```bash
python3 tools/contract_inventory/check_contracts.py
```

它会把源码中的路由表、`FrameType` 枚举、WS struct/discriminator、SQL
schema/table、config 叶 key、domain enum 与清册逐项对账。新增/删除/改名
而不同步清册，会直接失败。

## 2. IPC

帧格式：

```text
[length:u32 BE][type:u8][encoding:u8][payload:length-2 bytes]
length = 2 + payload.size()
 encoding: 0=json, 1=msgpack；默认 msgpack
```

FrameType（21 个，完整字段见 `ipc.json`）：

```text
0x01 Hello          0x02 HelloAck       0x03 Subscribe      0x04 SubscribeAck
0x05 Snapshot*      0x06 Diff*          0x07 Command        0x08 CommandAck
0x09 GatewayEvent   0x0A MarketDataPush 0x0B TradePush      0x0C QueryOrders*
0x0D QueryOrdersAck* 0x0E Heartbeat     0x0F HeartbeatAck   0x10 Goodbye
0x11 Resume         0x12 ResumeAck      0x13 TradeSnapshot  0x14 ServiceRequest
0x15 ServiceResponse
* 保留帧，当前使用 OpaqueBody 透传
```

关键语义：

- `MarketDataPush/TradePush.data` 是 gateway diff JSON，顶层形状分别见
  `payload_shapes.market_data_diff` / `trade_diff`；
- 非有限 double 编码为 `null`；`null`/缺省可选价格解码为
  `kUnknownDouble`（quiet NaN）；
- `Command` 以 `<op>:<rid>` 幂等，ACK 超时重发不得重复报单；
- `Resume{epoch,md_next_seq,td_next_seq}` 成功 replay；epoch 不匹配或缺口
  不可恢复时走完整 resync，交易需先对账；
- service registry：`auth`、`metrics`、`md_history`、
  `ctp_account`（仅 CTP 构建）。`auth.snapshot` 明确不返回 Bearer token。

## 3. node REST（55 条）

默认 `http://127.0.0.1:18081`，JSON/UTF-8。错误形状 `{"error":"..."}`；
命令层拒绝可以是 HTTP 200 + `{"success":false,...}`。

| 组 | 路由 |
|---|---|
| 健康/运维 | `GET /healthz`, `GET /readyz`, `GET /metrics` |
| 组合/账户 | `GET /accounts`, `POST /accounts`, `DELETE /accounts/{id}`, `GET /portfolio`, `GET /trading-status` |
| 节假日 | `GET /holiday/status` |
| 行情/K线/tick | `GET /quote/{symbol}`, `GET /quotes`, `GET /ticks/{symbol}`, `GET /kline/{symbol}/{duration_ns}`, `GET /kline-cache/status`, `GET /tick-cache/status` |
| 交易快照 | `GET /account`, `GET /orders`, `GET /trades`, `GET /positions`, `GET /trading-snapshot` |
| 报单/撤单/预检 | `POST /order`, `DELETE /order/{id}`, `POST /pre-insert`, `POST /orders/cancel-all` |
| 持仓操作 | `POST /positions/flatten`, `POST /positions/roll`, `POST /positions/reverse` |
| 任务 | `POST /task/target`, `DELETE /task/target/{id}`, `POST /task/order`, `DELETE /task/order/{id}`, `GET /tasks` |
| 算法 | `POST /algo`, `GET /algos`, `DELETE /algo/{id}` |
| 风控 | `GET /risk/status`, `POST /risk/rules`, `DELETE /risk/rules` |
| 合约/期权 | `GET /catalog/status`, `GET /catalog/instruments`, `GET /catalog/instruments/{id}`, `GET /catalog/options/products`, `GET /catalog/option-chain/{underlying}`, `GET /option/analytics/{underlying}`, `GET /option/surface/{underlying}` |
| 结算/银期 | `GET /settlement`, `GET /settlement/confirm-status`, `POST /settlement/confirm`, `GET /transfer/limits`, `GET /transfer/banks`, `GET /transfer/registration`, `GET /transfer/serial`, `POST /transfer/balance`, `POST /transfer` |
| WS 升级 | `GET /stream` |

账户作用域：

- 多账户模式：`?account=` 未知 -> 404；
- 单账户模式（`MultiAccountManager` 不存在）：任意非空 `account` 都映射到
  主 `TqApi`，不做校验；
- WS 每账户独立 `WebSocketHub`，切账户必须重连。

## 4. archive REST（17 条）

默认 query `http://127.0.0.1:18093`；ingest 独立监听（默认 18094）；另有
UDS tick socket。完整字段见 `rest_archive.json`。

```text
GET  /healthz                    GET  /v1/status
GET  /v1/klines                  GET  /v1/coverage
GET  /v1/ticks                   POST /v1/ticks/ingest
GET  /v1/services                GET  /v1/services/tick
GET  /v1/services/{name}         POST /v1/services/tick/start
POST /v1/services/tick/stop      GET  /v1/jobs
POST /v1/jobs                    GET  /v1/jobs/{id}
POST /v1/jobs/{id}/cancel        POST /v1/shutdown (v0.5.1 实际 404)
ANY  /<unknown>
```

archive 的唯一 DuckDB writer 是 `tqsdk-archived`；job journal 是独立 SQLite。
archive runtime golden 用例延后到 archive/backtest 可选阶段，但路由和 schema
已冻结。

## 5. WebSocket `/stream`

协议版本 1；文本 UTF-8 JSON 或 binary MessagePack；默认
`heartbeat_interval_ms=30000`。消息：

| 方向 | 类型 | 关键字段 |
|---|---|---|
| C->S | `subscribe` | `symbols`, `klines[{symbol,duration_ns,view_width}]`, `topics` |
| C->S | `unsubscribe` | `symbols`, `klines` |
| C->S | `ping` | — |
| S->C | `welcome` | `protocol`, `heartbeat_interval_ms`, `encoding` |
| S->C | `subscribed` | `symbols`, `klines`, `topics` |
| S->C | `unsubscribed` | `symbols`, `klines` |
| S->C | `snapshot` | `data` |
| S->C | `diff` | `seq`, `timestamp_ns`, `data` |
| S->C | `pong` | — |
| S->C | `error` | `error` |

`topics` 缺省或空数组只订阅行情；交易 topic 必须显式列出
`account/orders/trades/positions`。慢消费者先丢最旧消息，累计丢弃达到
`slow_consumer_close_after` 后断开，客户端重连并重新取快照。

## 6. 配置

| 入口 | 关键内容 |
|---|---|
| `config/gw.toml` | `[gateway].ipc`、`[md].kind`、`[td].kind`、`[td.sim]`、`[td.tq]`、`[ctp]`、`[tq_auth]`、`[runtime]` |
| `config/node.toml` | `primary_account`、`[[accounts]]`、`[serve]`、`[serve.auth]`、`[serve.ws]`、`[history]`、`[tick_sink]`、`[cache]`、`[audit]`、`[runtime]` |
| `config/archive.toml` | `[archive]`、`[archive.http]`、`[archive.tq]`、`[archive.tick]`、`[archive.daemon]`、`[archive.control]` |

include 规则：路径相对当前文件；后者覆盖前者；table 递归合并，标量和数组
替换；最大深度 32；禁止循环。node 不接受 `[tq_auth]`；跨机 TCP 必须 TLS。

## 7. DB schema

| 文件 | 表 |
|---|---|
| `sql/sqlite/node/kline/schema.sql` | `kline_bars`, `kline_series` |
| `sql/sqlite/node/tick/schema.sql` | `ticks`, `tick_series` |
| `sql/sqlite/archive/jobs/schema.sql` | `jobs` |
| `sql/sqlite/client/local_cache/schema.sql` | `instruments`, `klines`, `meta` |
| `sql/duckdb/archive/schema.sql` | `kline_bars`, `series_state`, `sync_runs`, `schema_meta` (version 2) |

SQLite 使用 WAL + synchronous=NORMAL + busy_timeout=5000。迁移只允许
`CREATE ... IF NOT EXISTS` 和新增列；已有列名/类型冻结。

## 8. 序列化约定

- 非有限 double -> `null`；`null`/缺省可选价格 -> `kUnknownDouble`；
- 时间戳/纳秒为整数，不允许 Rust 侧先经过 f64；
- 枚举按 magic_enum 名称序列化（`BUY/SELL/OPEN/...`），不可自造字符串；
- 实体 map 以字符串 id 为 key，不用数组；
- `changed_fields` 是 `uint64_t` 位图，diff 只含置位字段；
- JSON object key 顺序不属于契约。

## 9. 已知 v0.5.1 行为怪点（必须保留）

1. `POST /pre-insert` 返回单元素数组，而非对象；
2. 单账户模式 `?account=missing` 被接受并映射到主账户；
3. Sim 账户在首个 trade diff 前数值字段为 `null`，即使 `/readyz` 已 ready；
4. 保留 IPC 帧使用 opaque body；
5. `/metrics`、`/trading-status` 含易变字段，golden 使用 `shape` 或
   `volatile_paths`。

## 10. 变更流程

1. 修改对应 inventory JSON，写明兼容性决策；
2. 新增/修改 golden case，明确 `exact|shape|advisory` 和易变字段；
3. 重新生成 corpus 并审查 diff；
4. 运行 `python3 tools/contract_inventory/check_contracts.py`、
   `ctest -R 'Contract'`、`cargo test --offline --manifest-path rust/Cargo.toml`；
5. Phase 1+ 再跑 baseline-vs-candidate 差分。
