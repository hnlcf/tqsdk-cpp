# 协议与接口

本文描述 wire-level 契约。业务流见 [FLOWS.md](FLOWS.md)。

## 1. IPC

### 帧格式

```text
+--------+--------+----------+-------------------+
| length | type   | encoding | payload            |
| u32 BE | u8     | u8       | length-2 bytes     |
+--------+--------+----------+-------------------+
```

- `length` 包含 type + encoding + payload；
- 默认 `encoding=MessagePack`；可显式切回 JSON；
- payload 是强类型 body 的编码。TCP 跨机必须使用 TLS/mTLS，见 [IPC_TLS.md](IPC_TLS.md)。

### FrameType

| 编号 | 类型 | 方向/用途 |
|---|---|---|
| `0x01` | Hello | client -> core，握手 |
| `0x02` | HelloAck | 握手确认 |
| `0x03` | Subscribe | node -> gw，行情/K线订阅 |
| `0x04` | SubscribeAck | 订阅结果 |
| `0x05` | Snapshot | 首帧/恢复完整快照 |
| `0x06` | Diff | 增量 |
| `0x07` | Command | 报单/撤单 |
| `0x08` | CommandAck | 命令回执 |
| `0x09` | GatewayEvent | 连接/错误状态 |
| `0x0A` | MarketDataPush | gw -> node 行情 |
| `0x0B` | TradePush | gw -> node 交易 |
| `0x0C` | QueryOrders | 订单查询兜底 |
| `0x0D` | QueryOrdersAck | 查询结果 |
| `0x0E` | Heartbeat | 应用层心跳 |
| `0x0F` | HeartbeatAck | 心跳回应 |
| `0x10` | Goodbye | 优雅关闭 |
| `0x11` | Resume | 重连恢复 |
| `0x12` | ResumeAck | 恢复策略 |
| `0x13` | TradeSnapshot | 交易对账快照 |
| `0x14` | ServiceRequest | node -> gateway，通用服务调用（如 auth） |
| `0x15` | ServiceResponse | gateway -> node，服务结果 |

### 服务路由

`GatewayHost` 顶层拥有 md/td 和 service registry：

- `Subscribe` -> MD 服务；
- `Command` -> TD 服务；
- `ServiceRequest` -> 按 `service` 名路由到 `GatewayServiceRegistry`；
- 当前注册 `auth` 服务（TqAuth 公开快照、catalog_token、login、refresh、
  md_url、td_url、add_account）；公开快照不包含 Bearer token。
- 注册 `md_history` 服务：`method=fetch`，参数
  `{symbol,duration_ns,before_ns,limit}`，返回
  `{bars,has_more,source}`。它使用独立的历史 TQ 连接/窗口，不改变 live chart。

`ServiceRequest.params` 是服务私有参数，`ServiceResponse.result/error` 是服务结果；
`rid` 由 node 侧 `IpcClient::request_service()` 分配并关联响应。

### Seq / Epoch / Resume

- 上行 stream 带 `seq`，每连接 `epoch`；
- `Resume{epoch, md_next_seq, td_next_seq}`；
- epoch 相同且 seq 在 replay window 内 -> replay；
- epoch 不同/缺口不可恢复 -> 完整 resync；
- gateway 对每个连接维护独立 outbound stream 和 replay buffer。

### 命令幂等

`Command` 可能因 ACK 超时被 `IpcClient` 用同一 rid 重发。要求：

```text
key = "<op>:<rid>"
第一次 -> 执行 -> 缓存 CommandAck
重复   -> 直接返回缓存 ack，不再次报单
```

`GatewayIpcServer` 使用有界 `CommandAckCache` 实现。

## 2. REST

Base URL 默认 `http://127.0.0.1:18081`。

### 只读

| Method | Path | Body |
|---|---|---|
| GET | `/healthz` | `{"ok":true}` |
| GET | `/readyz` | readiness + md/td + `phase` + `expected_disconnect` |
| GET | `/metrics` | readiness + md/td + IPC + process counters + gateway snapshot + kline cache |
| GET | `/holiday/status` | holiday URLs/cache/date count/version |
| GET | `/catalog/status` | catalog loaded/source/count |
| GET | `/catalog/instruments` | `{instruments,count,catalog}` |
| GET | `/catalog/instruments/{id}` | instrument |
| GET | `/catalog/options/products` | option product list |
| GET | `/catalog/option-chain/{underlying}` | calls/puts/underlying quote |
| GET | `/quote/{symbol}` | quote snapshot |
| GET | `/quotes?symbols=A,B` | batched quotes |
| GET | `/kline/{symbol}/{duration_ns}?limit=N` | `{symbol,duration_ns,bars,has_more,next_before,source}` |
| GET | `/kline/{symbol}/{duration_ns}?before=<ns>&limit=N` | 严格早于 before 的历史页；`has_more` 指示是否还能继续左翻 |
| GET | `/kline-cache/status` | KlineStore status |
| GET | `/account?account=default` | account |
| GET | `/orders?account=default` | `{"orders":{...}}` |
| GET | `/trades?account=default` | `{"trades":{...}}` |
| GET | `/positions?account=default` | `{"positions":{...}}`；REST 隐藏零仓位 |
| GET | `/trading-snapshot?account=default` | account/orders/trades/positions 合并 |
| GET | `/ticks/{symbol}` | quote 固化 tick 快照（内存窗口） |
| GET | `/ticks/{symbol}?source=cache&limit=N` | TickStore 历史 tick |
| GET | `/tick-cache/status` | TickStore 状态 |
| GET | `/trading-status?account=default` | TradingStatus 快照 |
| GET | `/accounts` | 多账户列表与账户快照 |
| GET | `/option/analytics/{underlying}` | ATM + Black-Scholes Greeks |

K 线历史分页示例：

```http
GET /kline/KQ.m@SHFE.rb/60000000000?before=1795186620000000000&limit=300
```

```json
{
  "symbol": "KQ.m@SHFE.rb",
  "duration_ns": 60000000000,
  "bars": [{"datetime": 1795186440000000000, "open": 2999, "high": 3002, "low": 2997, "close": 3000, "volume": 42}],
  "has_more": true,
  "next_before": 1795186440000000000,
  "source": "tq",
  "limit": 300
}
```

- `before` 是排他的纳秒时间边界；`next_before` 可直接作为下一页游标；
- `source` 可能是 `stream`、`cache`、`tq` 或 `exhausted`；
- `has_more=false` 表示上游已到历史边界或返回短窗口；
- 当前 `adjust=forward|back` 的跨页历史分页返回 400；复权首屏仍可用，
  原因见 [KLINE_CACHE.md](KLINE_CACHE.md)。

### 写

| Method | Path | Body |
|---|---|---|
| POST | `/order?account=default` | `InsertOrderReq` JSON |
| DELETE | `/order/{id}` | 撤单 |
| POST | `/task/target?account=default` | TargetPosTask：`symbol,target_volume,mode,max_volume` |
| DELETE | `/task/target/{id}?account=default` | 取消并删除 target task |
| POST | `/task/order?account=default` | InsertOrderTask：`{order: InsertOrderReq}` |
| DELETE | `/task/order/{id}?account=default` | 取消并删除 order task |
| POST | `/algo?account=default` | AlgoOrderTask：冰山/高效冰山/TWAP |
| GET | `/algos?account=default` | 当前账户算法任务快照 |
| DELETE | `/algo/{id}?account=default` | 撤销算法任务及其活动子单 |
| GET | `/tasks?account=default` | 按账户过滤的任务状态列表（targets/orders/algos） |
| POST | `/risk/rules?account=default` | 给账户 TqApi 新增独立风控规则 |
| DELETE | `/risk/rules?account=default` | 清空该账户风控规则 |
| GET | `/risk/status?account=default` | 该账户当前规则数量 |

`InsertOrderReq` 关键字段：

```json
{
  "instrument_id": "SHFE.ao2701",
  "direction": "BUY",
  "offset": "OPEN",
  "price_type": "LIMIT",
  "limit_price": 2868.0,
  "time_cond": "IOC",
  "volume_cond": "ANY",
  "advanced": "FAK",
  "offset_leg2": "",
  "volume": 1
}
```

枚举按 magic_enum 名称序列化，例如 `BUY/SELL/OPEN/CLOSE/CLOSETODAY/ANY/BEST/FIVELEVEL/LIMIT/IOC/GFD/FAK/FOK`。
`advanced=FAK/FOK` 会由 `apply_advanced_order()` 映射为 `IOC + ANY/ALL`；
非 LIMIT 价格类型默认 IOC。

## 3. WebSocket `/stream?account=<id>`

不传 `account` 时使用 node 的默认账户；传未知账户返回 404。每个账户由独立的
`WebSocketHub` 提供服务，订阅表、快照、diff、限额都相互隔离。Web 前端在账户
切换时关闭旧连接并重新连接，避免把 A 账户的 trading diff 合并到 B 账户。

### 消息格式

文本 UTF-8 JSON。

### Welcome

```json
{"type":"welcome","protocol":1,"heartbeat_interval_ms":30000}
```

### Subscribe

```json
{
  "op":"subscribe",
  "symbols":["SHFE.rb2701"],
  "klines":[{"symbol":"SHFE.rb2701","duration_ns":60000000000,"view_width":200}],
  "topics":["orders"]
}
```

语义：

- symbols/klines 为增量订阅；
- **topics 缺省或空数组 -> 只订阅行情，不推送交易实体**；
- 连接级账户由 query `account` 选择；需要交易数据仍必须显式列出
  `account/orders/trades/positions`；
- 显式 topics 整体替换当前交易 topic 集合；
- 服务端回 `subscribed` + 首帧 `snapshot`。

### Snapshot / Diff

```json
{"type":"snapshot","data":{"quotes":{...},"klines":{...}}}
{"type":"diff","seq":1,"timestamp_ns":...,"data":{...}}
```

交易 diff 只包含该客户端显式订阅的 topic，且相同订单/成交/持仓/账户 JSON
不会重复发送。慢消费者队列达到 `max_queue`/`max_queue_bytes` 时先丢最旧消息；
累计丢弃达到 `slow_consumer_close_after` 后断开连接，客户端重连并重新取快照。

### Binary MessagePack

`/stream` 支持可选的 binary MessagePack：

```text
ws://host:port/stream?encoding=msgpack
```

服务端以 binary frame 发送与文本协议相同的 JSON 对象；服务端 welcome 中会
带 `"encoding":"msgpack"`。也可以通过 `[serve.ws].binary=true` 设置默认编码。
客户端发出的 subscribe/ping 仍可使用文本 JSON，便于调试。前端可通过
`VITE_WS_ENCODING=msgpack` 启用本地 decoder。

### Ping/Error

```json
{"op":"ping"}
{"type":"pong"}
{"type":"error","error":"..."}
```

## 4. 序列化约定

- 非有限 double（NaN/Inf）-> `null`；
- `null` -> `kUnknownDouble`；
- 时间戳：纳秒整数，交易/行情跨层使用 `TimeStamp=uint64_t`；
- 枚举字符串由 magic_enum 生成；
- 账户/订单/成交/持仓 key 使用字符串 id；
- K 线 duration 用纳秒整数。

## 5. CTP 价格归一化

CTP 各交易所支持的 `OrderPriceType` 不同：SHFE/INE 不接受 AnyPrice，DCE 等
交易所也会拒绝 BestPrice（错误 79）。node 侧统一转换为可报限价：

| 用户意图 | CTP 字段 |
|---|---|
| SHFE/INE BUY ANY | `LIMIT`, `upper_limit`, `IOC` |
| SHFE/INE SELL ANY | `LIMIT`, `lower_limit`, `IOC` |
| 任意交易所 BUY BEST | `LIMIT`, `ask_price1`, `IOC` |
| 任意交易所 SELL BEST | `LIMIT`, `bid_price1`, `IOC` |

缺少有效 quote 时本地直接拒绝，不发送非法 CTP 报单。DCE 的 AnyPrice
保留原生映射，`FIVELEVEL` 暂不改写。详见 [CTP.md](CTP.md)。

## 6. 错误与状态码约定

- REST 参数错误：400；
- 资源不存在：404；
- catalog/未 ready：503；
- 命令层拒绝：HTTP 200 + `{"success":false,"error":"..."}`；
- 业务/交易错误以 `Order.last_msg`/`CommandAck.error_msg` 表达；
- `/readyz` 503 但 body 中仍有 md/td 细状态，调用方应读取 body 而不是只看状态码。

## 7. UI transport contract

Web 前端只通过 node REST/WS 访问数据和交易，不链接 `tqsdk_core`：

- 初始快照用 REST，增量用 `/stream` snapshot/diff；
- WS 断线指数退避重连并重新发送显式 topics 订阅；
- K 线历史 REST + WS 增量合并，图表命令式更新；
- 交易 topics 必须显式包含 `account/orders/trades/positions`；
- `/readyz` 或 WS 未就绪时禁止报单。

## WebSocket 背压

`serve.ws` 支持 `max_queue`、`max_queue_bytes`、`slow_consumer_close_after`。
慢消费者首先丢最旧增量，达到断开阈值后服务端关闭连接；客户端重连后会重新收到
`welcome`、`subscribed` 和快照。`/metrics.ws` 暴露队列和慢断开计数。

## 交易运维 REST

```text
POST /pre-insert             # 保证金/手续费/最大可开手数预检，不下单
POST /orders/cancel-all      # 撤销当前账户活动委托
POST /positions/flatten      # 平掉全部或指定合约持仓
POST /positions/roll         # 同一方向移仓
POST /positions/reverse      # 反手
GET  /portfolio              # 多账户组合权益和持仓
```

`pre-insert` 使用 quote 的每手保证金/手续费；缺失时使用保守的 10% 保证金估算。
算法任务 API 和执行语义见 [ALGO_ORDERS.md](ALGO_ORDERS.md)：三类执行器均只下普通
限价子单，经过同一 `RiskManager`/网关校验，node 重启后任务状态不保留。
移仓/反手是立即提交的“平旧 + 开新”订单对，不保证两腿原子成交；实盘应结合
行情、风控和订单状态确认。
