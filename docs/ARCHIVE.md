# 全量历史归档（tqsdk-archive）

本文描述独立于 live node 的历史归档系统。目标是把当前活跃期货合约
（FUTURE、FUTURE_CONT、FUTURE_INDEX）的历史行情长期保存，并作为只读数据源
供回测、研究和 gateway 查询。

## 1. 边界

- 合约范围：`symbol.json` 中 `FUTURE`（仅 `expired=false`）、`FUTURE_CONT`、
  `FUTURE_INDEX`；当前为 870 + 89 + 89 = 1048 个序列。
- K 线周期：`1m 5m 10m 15m 30m 1h 2h 4h 1d 3d 1w 2w 1M 3M 12M`。
- 原生周期：`1m 5m 15m 30m 1h 2h 4h 1d 3d 1w 2w 1M`；
  派生周期：`10m ← 5m`、`3M ← 1M`、`12M ← 1M`，写入时标记
  `source=derived`。
- tick：只从归档工具上线后持续采集，不宣称存在历史回填。
- 不复用 live node 的 `market_cache.sqlite3`；live cache 仍然是 SQLite，
  归档使用独立 DuckDB + Parquet。

## 2. 存储布局

```text
archive/
  archive.duckdb
  ticks/
    exchange=SHFE/year=2026/month=11/
      part-<UTC timestamp>-<seq>.parquet
  manifests/
```

### DuckDB

```sql
kline_bars(
  symbol, duration_ns, datetime_ns,
  open, high, low, close,
  volume, open_oi, close_oi,
  source, updated_ns
)

series_state(
  symbol, duration_ns,
  earliest_ns, latest_ns, complete_before_ns,
  status, last_error, last_run_ns
)

sync_runs(run_id, started_ns, finished_ns, kind, status, message)
schema_meta(key, value)
```

`kline_bars` 对 `(symbol,duration_ns,datetime_ns)` 建唯一索引。写入时先进入
临时表，再删除同主键旧行并插入新行，保证重复抓取幂等。

### tick Parquet

tick 使用分片的 Parquet 文件，不追加已有文件。每个 part 文件包含：

```text
datetime VARCHAR, symbol VARCHAR,
last_price, highest, lowest, open, close,
pre_close, pre_settlement, average, turnover, open_interest,
volume,
bid_price1..5, ask_price1..5,
bid_volume1..5, ask_volume1..5
```

后续查询通过 DuckDB 的 `read_parquet('archive/ticks/**/*.parquet')` 视图完成。
按月压缩和合并由后续 `compact` 命令处理。

## 3. 进程与所有权

DuckDB 一个文件同一时间只允许一个进程读写；多进程只读模式也不能与写进程
共用。因此：

- `tqsdk-archive` 是唯一打开 `archive.duckdb` 的进程；
- K 线写入、tick Parquet 写入和 HTTP 查询都在 archive 内完成；
- gw 的 `ArchiveMdGateway` 只调用 archive HTTP API，不打开 archive 文件；
- 如果 archive 服务不可用，archive gateway 返回明确错误，不静默回退。

## 4. 查询服务

默认监听 `127.0.0.1:18093`：

```text
GET /healthz
GET /v1/status
GET /v1/klines?symbol=&duration_ns=&before_ns=&limit=
GET /v1/klines?symbol=&duration_ns=&start_ns=&end_ns=&limit=
GET /v1/coverage?symbol=&duration_ns=
GET /v1/ticks?symbol=&start_ns=&end_ns=&limit=   # 规划中
```

`/v1/klines?before_ns=` 返回严格早于游标的页，响应：

```json
{
  "symbol": "KQ.m@SHFE.rb",
  "duration_ns": 86400000000000,
  "bars": [],
  "has_more": true,
  "next_before": 1795186440000000000,
  "source": "archive",
  "limit": 200
}
```

如果配置了 token，请求需带：

```http
Authorization: Bearer <token>
```

## 5. Gateway 接口

节点或 gateway 配置：

```toml
[md]
kind = "archive"

[md.archive]
endpoint = "http://127.0.0.1:18093"
token = ""
```

`ArchiveMdGateway` 实现 `MarketDataGateway`：

- `fetch_kline_history()` → archive `/v1/klines`；
- `subscribe_kline()` → 取最近窗口并推送 kline diff；
- `subscribe()` 不提供实时 quote；
- 适用于回测、离线研究和历史查询，不替代 live TQ MD。

## 6. CLI

```bash
./build/tqsdk-archive -c config/archive.toml init
./build/tqsdk-archive -c config/archive.toml plan
./build/tqsdk-archive -c config/archive.toml status
./build/tqsdk-archive -c config/archive.toml serve
```

测试/导入：

```bash
./build/tqsdk-archive --db /tmp/a.duckdb init
./build/tqsdk-archive --db /tmp/a.duckdb import \
  --symbol SHFE.rb2701 --period 1m --file bars.json
./build/tqsdk-archive --db /tmp/a.duckdb query \
  --symbol SHFE.rb2701 --period 1m --before-ns 4000000000 --limit 100
```

## 7. 更新策略

- K 线不做盘中写入；默认在夜盘结束后（配置样例 `03:30`）由外部
  systemd timer / cron 调用归档任务。
- tick 采集仅在交易时段运行；tick 写入 Parquet，不与 DuckDB K 线写入冲突。
- 后续 TQ backfill 必须复用一条历史连接、全局并发 1、请求间限速、失败指数
  退避，并按 `series_state` 断点续跑。不能一页新建一条 TLS 连接，否则容易
  触发上游 IP 频控。
- 每日增量只拉最近窗口；发现 coverage 缺口时才向更早历史回填。

## 8. 当前实现状态

已实现：

- DuckDB schema、镜像 temp-table upsert、page-before/range 查询；
- 1048 个活跃合约/主连/指数与周期规划；
- `10m/3M/12M` 派生及测试；
- tick Parquet 分片写入；
- archive HTTP 查询服务；
- `ArchiveMdGateway`（archive 只读行情适配器）及 HTTP 集成测试；
- 配置示例 `config/archive.toml.example`。

尚未接入：

- 真实 TQ 历史 backfill/每日调度（等 TQ MD 恢复后接入）；
- 实时 tick 订阅与归档 daemon；
- DuckDB/Parquet 的 compact、ticks 查询和 systemd timer；
- 历史 tick 回填（免费 MD 不提供，需另接数据源）。

当前 TQ 免费 MD 端点受到 IP/端口级限制，实际抓取必须等待恢复；上述未完成
部分不应被标记为已通过。
