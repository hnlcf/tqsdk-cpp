# SimNow / CTP 验收

本文是 CTP 真实账户验收入口。架构和协议分别见
[ARCHITECTURE.md](ARCHITECTURE.md)、[CTP.md](CTP.md)。

## 1. 启动环境

```bash
cp config/live.local.env.example config/live.local.env
chmod 600 config/live.local.env
$EDITOR config/live.local.env

./scripts/run_live.sh --no-ui
```

默认 node：`http://127.0.0.1:18081`。

## 2. 单账户只读检查

```bash
python3 scripts/simnow_acceptance.py \
  --node-url http://127.0.0.1:18081 \
  --symbol SHFE.rb2701 \
  --metrics
```

覆盖 `/healthz`、`/readyz`、账户、持仓、订单、成交、quote、五档盘口和
WebSocket 订阅。默认不会下单。

## 3. 限价/撤单/错误单

```bash
python3 scripts/simnow_acceptance.py \
  --symbol SHFE.rb2701 \
  --orders --yes
```

脚本会：

1. 读取 quote 和 `price_tick`；
2. 提交远离盘口的小额限价单；
3. 确认订单可见；
4. 撤单并等待终态；
5. 提交 `volume=0` 错误单验证拒绝链路。

CTP 通常在 `is_error=true` 时报告异步拒绝；TQ TD 转发到 CTP 后，部分错误会以
`status=FINISHED + is_error=false + last_msg=CTP:报单字段有误` 的形式返回。
验收脚本同时识别这两种终态拒绝，不会把 TQ TD 的正常错误链路误判为 PASS 或
FAIL。

只预览不提交：

```bash
python3 scripts/simnow_acceptance.py --orders --dry-run
```

`--orders` 必须同时带 `--yes`，否则拒绝执行。若 `/readyz` 返回
`td.phase=settlement/closed/auction/non_trading`，脚本会以 SKIP 结束写操作，
不会在收盘/结算时段尝试报单。

### 3.1 CTP 交易偏移矩阵

在交易时段、node 已连接 SimNow 时执行：

```bash
NODE_URL=http://127.0.0.1:18083 \
SYMBOL=DCE.v2701 \
./scripts/ctp_trade_matrix.sh
```

覆盖 `OPEN / CLOSE / CLOSETODAY / CLOSEYESTERDAY`。每个场景使用远离盘口的
限价单并撤单，不使用市价单。脚本会先检查 `td.phase=open`，休市/午休直接
拒绝执行，避免把柜台闭市错误当成交易失败。

真实减仓需要显式执行，并会检查平今/平昨可用数量：

```bash
python3 scripts/ctp_close_position_probe.py \
  --node-url http://127.0.0.1:18083 \
  --symbol DCE.v2701 --side short \
  --offset CLOSETODAY --volume 1 --yes
```

脚本只接受正数手数，使用盘口限价而不是市价；如果未成交会撤销遗留的 GFD
订单，并重新读取 `/positions` 验证数量确实减少。`CLOSEYESTERDAY` 没有历史
持仓时会直接拒绝，不会伪造减仓结果。

部分成交、撤单竞态、资金和风控拒绝使用：

```bash
python3 scripts/ctp_stress_probe.py \
  --node-url http://127.0.0.1:18083 \
  --symbol DCE.v2701 \
  --partial-fill --cancel-race --funds --risk --yes
```

该脚本通过可见盘口深度构造部分成交；其他订单使用远月限价，并在退出前
撤单/确认终态。不要在 A soak 账户上执行。

2026-11-16 实测：A 账户 `CZCE.MA701` 平昨 1 手，`volume_short` 60 -> 59，
成交价为盘口限价；B 账户 `DCE.v2701` 平今 1 手，99 -> 98。CTP 的
`YdPosition` 是静态昨仓，不能作为当前昨仓；本项目已改为
`Position - TodayPosition` 计算并增加回归测试。

## 4. 市价/对价

市价和对价可能成交并产生持仓，默认关闭：

```bash
python3 scripts/simnow_acceptance.py \
  --symbol SHFE.rb2701 \
  --orders --yes \
  --include-market \
  --include-counterparty \
  --cleanup-market
```

SHFE 会在 node 侧转换为合法限价单：

- 市价 BUY -> 涨停价，SELL -> 跌停价；
- 对价 BUY -> 卖一价，SELL -> 买一价；
- 没有有效 quote/停板价时直接拒绝；
- `--cleanup-market` 只平掉测试期间新增的净持仓。

## 5. 报告和自测

```bash
python3 scripts/test_simnow_acceptance.py
```

报告默认写入：

```text
artifacts/simnow_acceptance_YYYYmmdd_HHMMSS.json
artifacts/simnow_acceptance_YYYYmmdd_HHMMSS.md
```

退出码：`0` 无 FAIL，`1` 有 FAIL，`2` 参数/安全确认失败。

## 6. 重启恢复

```bash
./scripts/ctp_recovery_test.sh
```

该脚本在隔离端口启动 gw/node，验证 gateway 重启、node 重启、`/readyz`
恢复以及 account/positions/orders 快照一致。建议阅读脚本顶部注释后使用
隔离配置：

```bash
NODE_URL=http://127.0.0.1:28081 \
GW_CONFIG=/tmp/ctp_recovery_gw.toml \
NODE_CONFIG=/tmp/ctp_recovery_node.toml \
./scripts/ctp_recovery_test.sh
```

## 7. TQ TD + SimNow

TQ TD 与 CTP TD 是两条独立链路。SimNow 期货账户可以通过 TQ OTG 的
`broker_name=simnow` 接入；`[tq_auth]` 仍需要快期账号，两者不能混用。

生成隔离配置时：

```toml
[td]
kind = "tq"

[td.tq]
broker_name = "simnow"
account_id = "<SimNow 资金账号>"
password = "<SimNow 密码>"
td_url = ""                 # 空时由 TqAuth 动态解析

[tq_auth]
enabled = true
user_name = "<快期账号>"
password = "<快期密码>"
```

然后使用同一个 HTTP 验收脚本：

```bash
python3 scripts/simnow_acceptance.py \
  --node-url http://127.0.0.1:18084 \
  --symbol DCE.v2701 \
  --orders --yes --metrics
```

注意：TQ OTG 对 `volume=0` 的错误单可能返回终态但 `is_error=false`，错误原因
放在 `last_msg`（例如 `CTP:报单字段有误`）。脚本已兼容这种返回形式。

TQ TD 的隔离进程回归可以直接运行：

```bash
python3 scripts/tq_td_simnow_acceptance.py \
  --orders --yes \
  --symbol DCE.v2701
```

它会从 `config/simnow_b.env` 读取 SimNow 账户、从 `config/live.local.env`
读取 TqAuth 账户，在临时 0700 目录启动 gw/node，不把凭据写入仓库。

## 8. 双账户

真实双账户流程见 [SIMNOW_DUAL_ACCOUNT.md](SIMNOW_DUAL_ACCOUNT.md)：

```bash
python3 scripts/simnow_dual_acceptance.py --orders --yes --symbol DCE.v2701
```

两个 Sim 网关的多账户路由验收见
[MULTI_ACCOUNT_ACCEPTANCE.md](MULTI_ACCOUNT_ACCEPTANCE.md)。

## 9. 连续交易时段

```bash
./scripts/ctp_week_preflight.sh
python3 scripts/ctp_week_soak.py --days 5          # dry-run
python3 scripts/ctp_week_soak.py --days 5 --execute
python3 scripts/ctp_daily_reconcile.py --out-dir artifacts/ctp_reconcile
```

CTP 账户在每日结算期间预期断线，不能把连续 24h 在线作为通过标准。正确口径：

```text
交易时段采样
  -> 收盘/结算前快照
  -> 预期断线
  -> 下一交易时段重连
  -> 对账 account/positions/orders/trades
```

## 10. 边界

- 验收脚本不启动 gw/node，复用 `run_live.sh` 或隔离配置；
- 真实下单必须显式 `--yes`，不要把脚本存在当成验收通过；
- 原始日志和 JSON/Markdown 报告写入 `artifacts/`，不提交 credentials；
- 部分成交受 SimNow 撮合和盘口深度影响，不作为稳定 PASS 条件；
- 当前真实 5 交易日结果以 `artifacts/` 和 [SOAK_PERF.md](SOAK_PERF.md) 为准。
