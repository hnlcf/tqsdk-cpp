# 算法下单（AlgoOrderTask）

## 1. 定位

算法下单不是交易所原生算法单。它的每一笔子单都是普通的 `LIMIT` 委托，仍然经过：

1. 前端参数校验；
2. `TqApi` / `RiskManager`；
3. 网关（Sim / CTP / TQ）校验；
4. 交易所撮合。

算法层只负责“拆多少、按什么价格拆、什么时候补下一笔”。因此：

- 算法任务不能绕过风控、保证金或交易所规则；
- 子单成交/撤单状态仍以 `Order` diff 为准；
- 任务运行期间 node 退出会丢失任务状态（当前没有持久化恢复）；
- 不保证完成总量，行情、资金、涨跌停、交易所限制都可能导致失败或部分成交。

实现文件：

- `include/tqsdk/node/trading/algo_tasks.h`
- `src/node/trading/algo_tasks.cpp`
- `src/node/serve/http_routes_task_risk.cpp`
- Web 前端 `board/apps/web/src/components/AlgoOrderDialog.tsx`
- 原生桌面端 `board/native/src/TqSdk.Desktop/AlgoOrderWindow.cs`
  （下单板「算法」按钮 + 「组件 → 算法任务」列表/撤销）

## 2. 支持的三类执行器

### 2.1 `ICEBERG`：冰山下单

- 同时最多 1 笔活动子单；
- 每笔最多 `display_volume` 手；
- 子单成交或撤销后，按当前盘口补下一笔，直到总量完成；
- 行情价格偏离挂单价超过半个 tick 时撤旧单，下一次更新按新价重报；
- `price_mode=PASSIVE` 表示买一/卖一挂单，`ACTIVE` 表示对手价。

适合不想一次性暴露完整委托量的场景。

### 2.2 `ENHANCED_ICEBERG`：高效冰山

- 同时最多 `levels` 笔活动子单（1–8，默认 2）；
- 每笔最多 `display_volume` 手；
- 第 0 档使用基准价，第 1..N 档逐档向被动方向展开
  （买：每档降 1 tick；卖：每档加 1 tick）；
- 有空档时优先复用最内侧的空档位；
- 任一子单成交后，下一次更新补充空缺档位。

适合在盘口附近同时挂多层小单，减少单笔暴露。它不是交易所的原生
“冰山/隐藏单”，只是本地拆单。

### 2.3 `TWAP`：定时拆单

- `duration_sec` 为总时长，`interval_sec` 为拆单间隔，后者不得大于前者；
- 每次间隔最多送出 `display_volume` 手；
- 目标进度使用“当前时间 + 一个间隔”的前瞻值计算，保证最后一拍能覆盖剩余量；
- 到期后最多再等待一个间隔让最后一笔活动子单成交；超时仍未成交则撤单并标记失败；
- 不承诺按时完成，只保证节奏可控。

## 3. 价格模式与偏移

| 字段 | 含义 |
|---|---|
| `price_mode=ACTIVE` | 买用卖一，卖用买一 |
| `price_mode=PASSIVE` | 买用买一，卖用卖一 |
| `price_offset_ticks` | 正数更积极：买加价、卖减价；单位是 `price_tick` |

实际价格 = 基准价 ± `price_offset_ticks × tick`，多档冰山再按档位向被动方向偏移。

## 4. REST API

### 4.1 创建任务

```http
POST /algo?account=default
Content-Type: application/json
```

```json
{
  "order": {
    "instrument_id": "SHFE.rb2701",
    "direction": "BUY",
    "offset": "OPEN",
    "price_type": "LIMIT",
    "limit_price": 3800,
    "time_cond": "GFD",
    "volume_cond": "ANY",
    "volume": 20
  },
  "algo": "ICEBERG",
  "price_mode": "PASSIVE",
  "display_volume": 2,
  "levels": 2,
  "duration_sec": 300,
  "interval_sec": 10,
  "price_offset_ticks": 0,
  "max_children": 1000
}
```

字段说明：

| 字段 | 必填 | 说明 |
|---|---|---|
| `order.instrument_id` | 是 | 合约 |
| `order.direction` | 是 | `BUY` / `SELL` |
| `order.offset` | 是 | `OPEN` / `CLOSE` |
| `order.volume` | 是 | 算法总量，单位手 |
| `algo` | 是 | `ICEBERG` / `ENHANCED_ICEBERG` / `TWAP` |
| `price_mode` | 是 | `ACTIVE` / `PASSIVE` |
| `display_volume` | 是 | 冰山单笔量或 TWAP 单笔上限 |
| `levels` | 否 | 高效冰山并发档位，1–8 |
| `duration_sec` | TWAP | 总时长，1–86400 秒 |
| `interval_sec` | TWAP | 拆单间隔，1..duration_sec 秒 |
| `price_offset_ticks` | 否 | 主动偏移，默认 0 |
| `max_children` | 否 | 子单上限，默认 1000，范围 1–100000 |

返回：

```json
{
  "success": true,
  "task_id": "algo-1",
  "account": "default",
  "algo": "ICEBERG",
  "snapshot": {
    "task_id": "algo-1",
    "account": "default",
    "algo": "ICEBERG",
    "status": "RUNNING",
    "symbol": "SHFE.rb2701",
    "direction": "BUY",
    "offset": "OPEN",
    "target_volume": 20,
    "filled_volume": 0,
    "children_sent": 0,
    "active_volume": 0,
    "active_children": 0,
    "elapsed_ms": 0,
    "message": ""
  }
}
```

### 4.2 查询任务

```http
GET /algos?account=default
GET /tasks?account=default   # 同时返回 targets / orders / algos
```

### 4.3 撤销任务

```http
DELETE /algo/{task_id}?account=default
```

撤销会移除 update hook、取消定时器，并撤销本任务当前所有活动子单。
已经成交的部分不会回滚。

## 5. 状态机

```text
RUNNING ──成交总量达到目标──────────► COMPLETED
   │
   ├──用户 DELETE / 进程对象析构────► CANCELLED
   │
   ├──连续 3 笔子单被拒─────────────► FAILED
   ├──子单数量达到 max_children─────► FAILED
   └──TWAP 到期仍未完成─────────────► FAILED
```

`filled_volume` 只统计终态子单的实际成交量；活动子单的剩余量体现在
`active_volume` / `active_children`。任务完成前不会重复超发总量。

## 6. 前端

交易终端右下角“算法下单”打开居中弹窗：

- 方向/开平、总手数、价格方式、价格偏移；
- 算法类型卡片：冰山下单、高效冰山、定时拆单；
- 冰山单笔显示量；高效冰山并发档位；TWAP 总时长/间隔/单笔上限；
- 创建后显示 task id、状态、成交进度；
- 下方列出本账户所有算法任务，运行中的任务可以撤销。

前端在 `CLOSE` 模式下会用当前持仓做数量提示和前置校验；后端仍以网关/风控
结果为准。

原生桌面端入口：

- 下单板底栏「算法」按钮打开参数弹窗：方向/开平、总量、算法、价格模式、
  显示量、偏移、最大子单为公共项；增强冰山额外显示并发档位，TWAP 额外
  显示时长/间隔，切换算法时只保留相关输入；
- 「组件 → 算法任务」打开任务列表，每秒刷新 `/algos`，可撤销运行中任务；
- 集成自检：`TQSDK_SELFTEST_ALGO=1` 创建冰山任务→列表确认→撤销，并写 JSON。

## 7. 测试

```bash
# 算法执行器：冰山拆单、多档并发、TWAP 节奏与完成
./build-041/tqsdk_tests --gtest_filter='AlgoTasks.*'

# REST：创建/列表/撤销/参数校验，以及 /tasks 聚合
./build-041/tqsdk_tests --gtest_filter='AlgoHttp.*'

# 前端：算法弹窗和 API 客户端
pnpm --dir board --filter tqsdk-board test -- --run
pnpm --dir board --dir apps/web exec playwright test e2e/trading-ops.spec.ts
```

覆盖点：

- 冰山总量 5、单笔 2：至少 3 笔子单，最终净持仓 5；
- 行情跳动后冰山撤旧价单并按新盘口重报，最终仍完成 5 手；
- 高效冰山 `levels=3`：同时保持 3 笔活动子单；
- TWAP 300ms/50ms：按间隔送单，最终成交 6/6；
- HTTP `POST /algo` 非法参数返回 400，合法请求可查询、可撤销；
- 前端断言创建 TWAP 时请求体包含 `algo=TWAP` 和正确合约，任务列表可撤销。

## 8. 已知限制

- 任务状态不持久化，node 重启后算法任务丢失；
- 不支持暂停/恢复/修改参数，只能撤销后重建；
- 不模拟交易所隐藏单，子单在盘口可见；
- `ENHANCED_ICEBERG` 是本地多档拆单，不是交易所原生高级冰山；
- TWAP 使用 node 本地 `steady_clock`，不跟随交易所交易时段；夜盘/节假日
  需要调用方自行控制启动时间；
- `CLOSE` 算法不会自动校验今昨仓和可平数量，前端只做提示，最终由网关处理；
- 不做跨账户/组合保证金优化。
