# 执行任务：TargetPosTask / InsertOrderTask

## 1. 设计

执行任务建立在 `TqApi` 的 update hook 上：

```text
md_loop / td_loop / wait_update
        │
        └─ run_update_hooks()
              ├─ TargetPosTask::on_update
              └─ InsertOrderTask::on_update
```

任务不直接持有网关，也不自行阻塞等待；它只通过 `TqApi`：

- `get_quote()` 读取行情；
- `data().positions` 读取净持仓；
- `insert_order()` 提交任务单；
- `cancel_order()` 撤销任务单；
- risk manager 在执行前统一检查。

因此任务和普通策略、node serve 共用同一个核心 strand，保持单线程数据所有权。

## 2. TargetPosTask

头文件：

```cpp
#include "tqsdk/node/trading/order_tasks.h"
```

用法：

```cpp
TargetPosTask task(api, "SHFE.rb2701",
                   TargetPosPriceMode::ACTIVE,
                   TargetPosOptions{.max_volume = 0});
task.set_target_volume(2);   // 目标净多 2 手
// 之后持续调用 api.wait_update()
task.set_target_volume(0);   // 目标净持仓 0
task.cancel();
```

### 2.1 语义

- target 是**净持仓**：正数多、负数空。
- 自动根据当前 long/short 和在途订单计算 delta。
- 需要增加净持仓时优先买平空头，再买开；需要减少时优先卖平多头，再卖开。
- 平仓使用 `CLOSE`，由网关按 SHFE/INE/GFEX 规则拆平今/平昨。
- 同一任务最多一笔在途报单，避免重复下单。
- `max_volume` 非 0 时拆单，每笔不超过该值。

### 2.2 价格模式

| 模式 | 买价 | 卖价 |
|---|---|---|
| `ACTIVE` | 卖一 | 买一 |
| `PASSIVE` | 买一 | 卖一 |
| `CUSTOM` | `price_provider` | `price_provider` |

行情不足或价格无效时，任务等待下一次更新，不发出错误价格。

### 2.3 生命周期

- 构造函数注册 update hook；
- `set_target_volume()` 会 `notify_update()` 唤醒等待；
- `cancel()` 注销 hook、撤销本任务活动委托；
- 析构自动 `cancel()`；
- 任务必须在 `TqApi` 生命周期内创建和销毁；API close 前应先销毁任务。

### 2.4 追价与边界

行情价格变化时，任务会撤销旧价单，并在旧单终态后的下一轮更新按新价重报
（Cancel/Replace）。撤单在途时暂停新开仓，避免重复委托。

当前边界：

- 追价以 quote 的 price_tick 为最小偏离判断；没有 quote 时不报单；
- 平今/平昨优先级由网关的 CLOSE 规则处理；
- 交易所最小开仓手数尚未强制校验；
- 后续增加任务执行统计（提交/成交/撤单）和可配置追价间隔。

## 3. InsertOrderTask

`InsertOrderTask` 持续补单，直到目标数量全部成交或重试次数耗尽。

```cpp
InsertOrderReq req;
req.instrument_id = "SHFE.rb2701";
req.direction     = Direction::BUY;
req.offset        = Offset::OPEN;
req.price_type    = PriceType::LIMIT;
req.limit_price   = 3000;
req.volume        = 3;

InsertOrderTask task(api, req, 20);
// 任务自动 start；也可显式 task.start()
```

- 订单终态后累计已成交量；
- 未全部成交则在后续 update 中补发剩余手数；
- `cancel()` 注销任务并撤销活动委托；
- `InsertOrderUntilAllTradedTask` 是对齐官方命名的别名类型。

## 3.1 AlgoOrderTask

`TargetPosTask` 只调整净持仓，不能表达“定时拆单/冰山显示量”。需要按节奏或按
盘口分批时使用 `AlgoOrderTask`：

- `ICEBERG`：单档冰山；
- `ENHANCED_ICEBERG`：多档并发冰山；
- `TWAP`：定时拆单。

每个子单仍是普通限价单，经过相同 `RiskManager` 和网关校验。REST：

```text
POST   /algo?account=default
GET    /algos?account=default
DELETE /algo/{task_id}?account=default
```

完整字段、状态机、执行细节和限制见 [ALGO_ORDERS.md](ALGO_ORDERS.md)。

## 4. REST 验收接口

node 额外提供 P0 验收接口（不是官方 TqApi JSON 协议）：

```text
POST /task/target
{
  "symbol": "SHFE.rb2701",
  "target_volume": 0,
  "mode": "ACTIVE",
  "max_volume": 0
}

DELETE /task/target/{task_id}

POST /task/order
{
  "order": { ...InsertOrderReq... }
}

DELETE /task/order/{task_id}

GET /tasks
```

这些接口主要用于 SimNow 验收和前端/运维探针。正式策略应优先使用 C++ `TqApi` + task 对象。

## 5. 测试

```bash
ctest --test-dir build-ui -R OrderTasks --output-on-failure
```

覆盖：

- TargetPosTask 开多/平多；
- 在途委托不重复下单；
- InsertOrderTask 补单至全成；
- RiskRule 在网关前拒绝订单。

## 6. 预检、全撤、平仓、移仓和反手

这些是账户级运维操作，当前通过 `TqApi` 和 REST 暴露：

```text
TqApi::pre_insert_order(req)       # 本地估算，不下单
TqApi::cancel_all_orders()         # 撤销当前账户所有 ALIVE 委托
TqApi::flatten_positions(symbol)   # 平掉指定/全部持仓
TqApi::roll_position(req)          # 同方向移仓
TqApi::reverse_position(req)       # 多翻空/空翻多
```

对应 REST：

```text
POST /pre-insert
POST /orders/cancel-all
POST /positions/flatten
POST /positions/roll
POST /positions/reverse
GET  /portfolio
```

预检优先使用 quote 的 `margin`/`commission`；缺失时按价格、合约乘数和 10%
保证金率做保守估算，不能替代柜台最终校验。

移仓和反手当前是顺序提交的“平旧 + 开新”订单对，不是交易所原子组合单：
旧仓尚未成交时新仓也可能已发出，且两腿都受账户可用资金和风控约束。实盘使用
时应先检查 `/pre-insert`、确认旧单成交，再处理新仓；后续可升级为等待旧腿
终态的 RollTask/ReverseTask。
