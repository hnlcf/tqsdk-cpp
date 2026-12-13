# 全量历史归档（tqsdk-archived / tqsdk-archive-cli）

本文描述独立于 live node 的历史归档系统。目标是把当前活跃期货合约
（FUTURE、FUTURE_CONT、FUTURE_INDEX）的历史行情长期保存，并作为只读数据源
供回测、研究和 gateway 查询。

## 1. 边界

- 合约范围：`symbol.json` 中 `FUTURE`（仅 `expired=false`）、`FUTURE_CONT`、
  `FUTURE_INDEX`；当前为 870 + 89 + 89 = 1048 个序列。
- K 线周期：`1m 5m 10m 15m 30m 1h 2h 4h 1d 3d 1w 2w 1M 3M 12M`。
- 原生周期：`1m 5m 15m 30m 1h 2h 4h 1d 3d 1w 2w`；
  派生周期：`10m ← 5m`、`1M ← 1d`、`3M ← 1M`、`12M ← 1M`，写入时标记
  `source=derived`。TQ 免费 MD 对 `1M` 会直接断开连接，因此归档用日线
  按自然月派生 1M；这不是“原生 1M”。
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
-- 查询按主键取 updated_ns 最新版本；普通索引，不是 UNIQUE


series_state(
  symbol, duration_ns,
  earliest_ns, latest_ns, complete_before_ns,
  status, last_error, last_run_ns
)

sync_runs(run_id, started_ns, finished_ns, kind, status, message)
schema_meta(key, value)
```

`kline_bars` 采用 append-only 版本化存储：每次 upsert 写入一批带
`updated_ns` 的行，查询按 `(symbol,duration_ns,datetime_ns)` 取
`updated_ns` 最新的版本。`(symbol,duration_ns,datetime_ns)` 只建普通 lookup
索引，不建 UNIQUE INDEX，绕开 DuckDB 1.5.6 在大页写入时 OR REPLACE /
ON CONFLICT 的索引删除崩溃。

`series_state` 同样 append-only；读取时取 `last_run_ns` 最新一条。重复抓取
不会破坏历史，重复行由查询层去重；后续 `compact` 可物理合并旧版本。

### tick Parquet

tick 使用分片的 Parquet 文件，不追加已有文件。目录按
`exchange=<EX>/year=<YYYY>/month=<MM>/part-<microseconds>-<seq>.parquet`
分区，每个 part 文件包含：

```text
datetime VARCHAR, symbol VARCHAR,
last_price, highest, lowest, open, close,
pre_close, pre_settlement, average, turnover, open_interest,
volume,
bid_price1..5, ask_price1..5,
bid_volume1..5, ask_volume1..5
```

`/v1/ticks` 的“最新 N 条”查询分两步：

1. 先从 symbol 推导交易所，只打开该交易所分区；按文件名倒序取最新 512 个
   shard（文件名前缀是 flush 微秒时间戳），通常几十毫秒到数百毫秒即可命中
   活跃合约；
2. 若最新 shard 内的结果不足 `limit`（例如查询只出现在旧文件中的冷门合约），
   再回退到该交易所的完整 `read_parquet('.../exchange=XXX/**/*.parquet')`。

查询仍使用 `ORDER BY datetime DESC LIMIT ?` 保证跨 shard 排序正确；快查失败或
结果不足时不会返回不完整页。按月压缩和合并由后续 `compact` 命令处理。

本机对 6.8 万个 tick shard 的隔离 daemon 实测（2026-11-25）：

- `DCE.m2701 --limit 10`：优化前约 11.3 秒，快查路径约 0.16–0.18 秒；
- 只存在于旧 shard 的冷门合约会走全交易所回退，约 2.4 秒，但结果完整；
- 快查窗口固定为最新 512 个 shard；这是活跃合约的常见路径，不是 SLA 承诺。修改
  实现后需要重启 `tqsdk-archived` 才会生效。

tick flush 先写 `_tick_import` 临时表，再 `COPY ... TO ... (FORMAT PARQUET)`。
临时表导入必须使用 `duckdb_appender`，不要改回 33 参数 prepared INSERT：
每 5 秒重复 flush 会触发 DuckDB `duckdb_execute_prepared`/`VectorCache`
分配崩溃（core 栈在 `std::vector<duckdb::Vector>::_M_realloc_append`）；
`ArchiveDb.WritesManyTickParquetShardsWithoutExecCrash` 用 12×2000 ticks
回归这条路径。

## 3. 进程与所有权

DuckDB 一个文件同一时间只允许一个进程读写；多进程只读模式也不能与写进程
共用。因此：

- `tqsdk-archived` 是唯一打开 `archive.duckdb` 的进程；`tqsdk-archive-cli` 只通过 HTTP 控制；
- K 线写入、tick Parquet 写入和 HTTP 查询都在 archive 内完成；
- node 的 `HistoryRouter` 只调用 archive HTTP API，不打开 archive 文件；
- gw 只连接实时上游，不构造 archive gateway；
- archive 不可用时历史路由按配置显式回退，不静默伪装成功。

## 4. 查询与 ingest 服务

默认 query 监听 `127.0.0.1:18093`，tick ingest 默认独立监听
`127.0.0.1:18094`：

```text
# query listener
GET /healthz
GET /v1/status
GET /v1/klines?symbol=&duration_ns=&before_ns=&limit=
GET /v1/klines?symbol=&duration_ns=&start_ns=&end_ns=&limit=
GET /v1/coverage?symbol=&duration_ns=
GET /v1/ticks?symbol=&limit=
GET /v1/jobs
GET /v1/services

# ingest listener
POST /v1/ticks/ingest
GET  /healthz
GET  /v1/status
```

主 query listener 对 `POST /v1/ticks/ingest` 返回 404，避免查询 token
同时拥有 tick 写权限。ingest listener 使用 `[archive.http].ingest_token`，
只允许 ingest/health/status 路径。

`POST /v1/ticks/ingest` 接收 node `ArchiveTickSink` 的批量 tick：

```json
{"idempotency_key": "node-...", "ticks": [{"instrument_id": "SHFE.rb2701", "datetime": "2026-11-23 14:00:00.000000", "...": "Tick 全字段"}]}
```

ingest 先进入有界 `ArchiveTickWriter` 队列，由后台线程按
`writer_flush_ms` 落盘；队列满返回 503。文件按交易所/年/月分区并按
`rotation_bytes` 轮转，`compact` job 负责合并小文件。

同一进程还提供 Unix Socket JSON 入口：

```text
unix://<archive.http.tick_socket>
```

请求/响应均为一行 JSON，字段与 HTTP ingest 相同。node 可直接配置：

```toml
[tick_sink]
endpoint = "unix:///run/tqsdk/archive-tick.sock"
```

archive 自己的 TQ tick service 与 node TickSink 二选一，避免重复落盘。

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

## 5. node 历史路由

历史数据不再伪装成 gw 的实时 `MarketDataGateway`。gw 只负责实时上游；
node 通过 `HistoryRouter` 做 archive-first 历史查询：

```toml
# node.toml
[history]
archive_endpoint = "http://127.0.0.1:18093"
archive_token = ""
archive_first = true
tq_fallback = true
```

```text
node TqApi::kline_history
  -> SQLite live cache（短期缓存）
  -> HistoryRouter
       -> ArchiveMdGateway / archive HTTP
       -> 未覆盖 / 不可用 -> 回退 remote gw 的 history 接口
```

规则：

- archive 返回非空页 → 直接使用；
- archive 返回空页 → 必须由 `/v1/coverage` 证明 `history_complete` 且请求游标
  在 archive 窗口内，否则回退；
- archive 不可用时按 `tq_fallback` 明确回退，不静默伪装成功；
- `ArchiveMdGateway` 仍可作为纯历史/回测网关使用，但不再进入 gw 的实时
  网关工厂；gw 配置 `md.kind=archive/composite` 会明确失败；
- `HistoryRouter` 只处理历史，不参与实时 quote/trade 订阅。

## 6. tqsdk-archived / tqsdk-archive-cli

`tqsdk-archived` 是唯一打开 `archive.duckdb` 的进程，启动时自动建表/检查 schema。
`tqsdk-archive-cli` 只通过 HTTP 控制 daemon 和查询数据，不直接打开 DuckDB。

```bash
# 启动长期 daemon（HTTP + 可选 tick + 定时 update）
./build/tqsdk-archive-cli -c config/archive.toml start
./build/tqsdk-archive-cli -c config/archive.toml status
./build/tqsdk-archive-cli -c config/archive.toml tick start
./build/tqsdk-archive-cli -c config/archive.toml tick status
./build/tqsdk-archive-cli -c config/archive.toml tick stop

# 原生周期深度回填：单序列 / 全部活跃合约
./build/tqsdk-archive-cli -c config/archive.toml backfill \
  --symbol KQ.m@SHFE.rb --period 1d
./build/tqsdk-archive-cli -c config/archive.toml backfill --all --workers 1

# 临时跳过某个原生周期（例如先不抓 1m，先完成其它周期）
./build/tqsdk-archive-cli -c config/archive.toml backfill --all --skip-period 1m
TQSDK_ARCHIVE_SKIP_PERIODS=1m ./scripts/archive_priority_backfill.sh

# 每日最新窗口：多合约 ins_list 批量 + 本地 diff
./build/tqsdk-archive-cli -c config/archive.toml update --all

# 只优先回填主连 + 指数（FUTURE_CONT / FUTURE_INDEX），复用已有 DB
./build/tqsdk-archive-cli -c config/archive.toml backfill --all --priority
./build/tqsdk-archive-cli -c config/archive.toml derive --all --priority

# 由本地数据生成 1M/10m/3M/12M
./build/tqsdk-archive-cli -c config/archive.toml derive --all

# 查询已写入的 tick Parquet
./build/tqsdk-archive-cli -c config/archive.toml ticks \
  --symbol SHFE.rb2701 --limit 100

# 通过 daemon job 导入 JSON bars
./build/tqsdk-archive-cli -c config/archive.toml import \
  --symbol SHFE.rb2701 --period 1m --file bars.json

# 只读查询 / 规划（不打开 DuckDB）
./build/tqsdk-archive-cli -c config/archive.toml query \
  --symbol SHFE.rb2701 --period 1m --limit 100
./build/tqsdk-archive-cli -c config/archive.toml plan --list-symbols

# 直接运行 daemon（不经过 CLI，适合 systemd）
./build/tqsdk-archived -c config/archive.toml
```

`tqsdk-archived` 启动时会自动检查并初始化 schema；推荐使用
`tqsdk-archive-cli` 入口，避免出现第二个 DuckDB writer。

## 7. 更新策略

- K 线不做盘中写入；默认在夜盘结束后（配置样例 `03:30`）由外部
  systemd timer / cron 调用归档任务。
- tick 采集仅在交易时段运行；tick 写入 Parquet，不与 DuckDB K 线写入冲突。
- TQ backfill 每个 worker 复用一条历史连接，默认 1 个 worker。实测 6/8 个
  并发连接会触发 TQ 读超时，建议保持 1（最多 2）。每 200 次请求主动重连，
  避免服务端 chart 状态过多。
- 主 host 超时/失败后自动尝试 `[archive.tq].fallback_hosts`（默认
  `openmd.shinnytech.com`），连接超时 4 秒，避免卡死在一个被限流的 IP。
- 为绕过 TQ 对 `view_width=1001` 提前返回 `more_data=false` 的行为，archive
  固定请求 `view_width=2000`（服务端上限），因此翻页不会被截断；CLI 的
  `--limit` 只是提示，归档实际按 2000 根窗口入库。
- 每日增量使用 `update --all`：按周期/交易所分组，一次 `set_chart` 的
  `ins_list` 请求同组多个合约；落库前对比本地最新窗口，只写新增或修订 bar。
  首次完整回填使用 `archive_backfill_all.sh`。
- `series_state.history_complete=true` 表示已经用空页/短页确认本地历史到底；
  深度 backfill 会直接跳过这类 series，避免重复请求。
- `--skip-period` / `TQSDK_ARCHIVE_SKIP_PERIODS` 只影响本次 backfill/update
  的周期选择，不修改已有数据；10m 派生自 5m，跳过 1m 不会影响 10m。
  之后仍可单独执行 `backfill --symbol ... --period 1m` 补齐 1m。
- 需要先覆盖主连/指数时使用 `archive_priority_backfill.sh` 或
  `backfill --all --priority`；该模式不会删除已有 archive 数据，只追加/更新
  目标合约。
- 首次全市场回填由 daemon job 执行，和 HTTP/tick 共享同一个 DuckDB writer
  锁；长回填期间 tick 不会丢失，但查询/写入会出现锁竞争。建议在周末/长假
  运行，并按需限制 `--max-symbols`。
- daemon 是唯一 DuckDB writer；不要另起 `tqsdk-archived` 进程或第二个 daemon。
  tick 通过 service 启停，K 线通过 job 排队，不再需要为了日更停 tick 服务。

## 8. TQ 代理池（默认关闭）

`[archive.proxy]` 默认关闭，不配置时 archive 直连 TQ。开启后 archive 通过
本地 HTTP CONNECT 代理连接 TQ，TLS/SNI 仍然指向 TQ，代理只转发 TCP 隧道，
不做 TLS 中间人。

```toml
[archive.proxy]
enabled = false
type = "http"
host = "127.0.0.1"
port = 11001

[[archive.proxy.pool]]
name = "p1"
type = "http"
host = "127.0.0.1"
port = 11001
```

- `enabled=false` 时忽略 `pool`，行为与直连完全一致；
- 开启后 `pool` 中每个入口分配给一个 worker；worker 数超过代理数会
  自动截断，避免多个 worker 共用同一出口 IP；
- 连接/TLS 读写失败后会切到下一个代理，series cursor 由 `series_state`
  续跑；
- 当前只实现 `http`/`mixed`（HTTP CONNECT）；SOCKS5 尚未接入。

本机已经准备好 4 个独立出口的本地入口 `127.0.0.1:11001..11004`，
由单独的 sing-box 进程提供，不在 archive 仓库存放凭据：

```bash
python3 scripts/setup_archive_proxy_pool.py --count 4
./scripts/archive_proxy_pool.sh start
./scripts/archive_proxy_pool.sh status
./scripts/archive_proxy_pool.sh check
```

可以用下面的命令确认四个入口确实对应不同出口：

```bash
for p in 11001 11002 11003 11004; do
  curl -sS --max-time 10 -x "http://127.0.0.1:$p" https://api.ipify.org
  echo
done
```

验证完成后再把 `enabled` 改为 `true`，并用：

```bash
tqsdk-archive-cli -c config/archive.toml backfill --all --priority --workers 4
```

注意：代理池只解决“每个 worker 一个出口”的网络层并发；TQ 是否仍按账号/
设备做全局限流，必须通过小范围 canary 验证，不能假设 4 个 IP 必然等于
4 倍吞吐。

## 9. tqsdk-archived / tqsdk-archive-cli

archive 的长期在线形态拆成两个入口：

```text
tqsdk-archived    单进程 DuckDB owner + HTTP + tick + update + job worker
tqsdk-archive-cli 通过 HTTP 控制 daemon，不打开 DuckDB
```

启动：

```bash
tqsdk-archive-cli -c config/archive.toml start
tqsdk-archive-cli -c config/archive.toml stop
tqsdk-archive-cli -c config/archive.toml shutdown   # stop 的别名
tqsdk-archive-cli -c config/archive.toml status
tqsdk-archive-cli -c config/archive.toml tick start
tqsdk-archive-cli -c config/archive.toml tick status
tqsdk-archive-cli -c config/archive.toml tick stop
```

`stop` 和 `shutdown` 是同一个命令：发送 SIGTERM，然后默认等待 60 秒让
job/tick 自行取消并 flush；`--wait-seconds` 可调整等待时间。SIGTERM 由**独立的
signal 线程**接收，先设置 `stopping`，直接 `cancel_running()` 正在执行的 job、关闭
tick，再回到主 io_context 取消 scheduler/job 定时器；**queued job 不取消**，
下一次启动会继续执行。最后关闭 HTTP/UDS、执行 `TickWriter.flush` 并删除 pid 文件。
这样即使主线程正在执行 DuckDB 查询或回填任务，`stop` 也不会表现为“信号完全没收到”。
收到 SIGTERM 后不是立刻 `_exit()`；当前 DuckDB 同步调用或网络 fetch 结束后才会收敛，
因此 `stop` 超时时应看 `run/archived.log`，不要直接 SIGKILL。`start` 只做进程启动，所有业务参数来自配置或 job：

```toml
[archive]
db = "archive/archive.duckdb"
# DuckDB 内存上限；超出后 spill 到 temp_directory，避免整机 OOM
memory_limit = "4GB"
temp_directory = "run/archived-tmp"
max_temp_directory_size = "20GB"

[archive.universe]
all = true
priority = false
skip_periods = []

[archive.daemon]
update_interval_seconds = 1800
initial_update = false
default_workers = 1
max_queued_jobs = 64
jobs_db = "run/archived-jobs.sqlite3"
job_retention_days = 7

[archive.tick]
enabled = true
batch_size = 2000
flush_interval_ms = 5000
subscribe_chunk = 200
writer_flush_ms = 1000
rotation_bytes = 268435456
compact_retain_hours = 720

[archive.http]
bind = "127.0.0.1"
port = 18093
token = "query-token"
ingest_enabled = true
ingest_bind = "127.0.0.1"
ingest_port = 18094
ingest_token = "ingest-token"
tick_socket = "run/archive-tick.sock"
tick_socket_enabled = true
```

内存与 OOM 防护：

- `memory_limit` 默认 `4GB`，DuckDB 超出后 spill 到 `temp_directory`；
- `temp_directory` 默认 `run/archived-tmp`，应在有空间的真实磁盘上，不要指向容量很小的 tmpfs；
- `max_temp_directory_size` 限制 spill 上限；
- `/v1/status` 是快速健康/内存状态，不扫描 18GB 级 `kline_bars`，不会阻塞 stop；
- 详细行数统计只在内部 `status_json(true)` 使用，不作为 HTTP 健康检查；
- `/v1/status` 会返回实际生效的 `memory_limit/temp_directory/max_temp_directory_size`；
- 修改这些字段后必须重启 `tqsdk-archived` 才生效；正在运行的全量回填不会被热更新。

`status` 曾经阻塞的根因是：HTTP 状态接口每次执行
`SELECT count(*) FROM (SELECT DISTINCT symbol,duration_ns,datetime_ns FROM kline_bars)`，
在 18GB 级库上要扫描全表；HTTP 服务又是单线程，所以这个慢查询会挡住后续
`status`/`stop` 控制请求。现在 `/v1/status` 走快速路径（`detailed=false`，
`kline_rows=null`），只读配置和内存状态，不再扫描 K 线表。

job journal 默认写入 `run/archived-jobs.sqlite3`，不写 `archive/` 数据目录。
首次以新默认路径启动时，如果检测到旧版 `archive/jobs.sqlite3` 且新文件不存在，
会用 SQLite backup 做一次只读迁移；旧文件保留不删。迁移失败只告警，不阻止
daemon 启动。若明确配置了 `jobs_db`，则完全按配置路径执行，不做迁移覆盖。

job 日志与排队：

- job 入队时打印 `job <id> <kind> queued priority=...`，开始时打印
  `job <id> <kind> start priority=... all=... symbols=...`；
- `update` 每 10 个 batch（或 30 秒）打印 `update done/total ... fetched/changed/failed`，
  `job list` 的 `progress` 也会随 batch 推进；
- `backfill` 打印 `backfill begin jobs=... workers=...`，每完成一个
  symbol/period 打印 `backfill <symbol> <period> pages=... bars=... status=...`；
- job 结束打印 `succeeded/cancelled/failed elapsed_ms=...`；返回结果
  `ok=false` 会标记为 `failed`，不会把“有失败 symbol”的任务记成成功；
- 周期 update 与用户 backfill 现在同用 FIFO 优先级，且相同参数的 update
  不会重复入队；启动恢复时会取消重复 queued job，并把旧版遗留的
  `update priority=100` 归一化为 0，避免 backfill 长期排队；
- 启动时 `initial_update=false`（默认）不会立即提交 update，而是在第一个
  `update_interval_seconds` 周期后提交；显式设置 `initial_update=true` 会在启动时
  尝试提交一次，如果 journal 里已有相同参数且 queued/running 的 update 则跳过。
  `update_interval_seconds<=0` 时只有 `initial_update=true` 的那一次（或完全不提交）；
- 如果日志里只有 `tick flushed`，先执行 `job list` 看 `update/backfill` 的
  `state`。旧二进制不会打印上述 job 生命周期日志，升级后必须重启
  `tqsdk-archived` 才生效。

提交任务时 job params 自包含：

```bash
tqsdk-archive-cli -c config/archive.toml backfill --all --workers 8
tqsdk-archive-cli -c config/archive.toml update --all
tqsdk-archive-cli -c config/archive.toml derive --all
tqsdk-archive-cli -c config/archive.toml compact
tqsdk-archive-cli -c config/archive.toml job list
tqsdk-archive-cli -c config/archive.toml job get job-1
```

`compact` 是对 tick 小文件做合并的 job，不是 daemon 启动动作。

控制接口是 archive HTTP 服务上的 `/v1/jobs` 和 `/v1/services`，受
`[archive.http].token` 保护。`/v1/services` 现在返回统一 service registry：
`tick`、`tick_ingest`、`jobs`、`update_scheduler`、`job_runner`、`query`。
job 先按 priority、同优先级再按创建时间选择；周期 update 不再使用高优先级
抢占，相同参数已有活跃 job 时不会重复入队。job 支持进度和运行中取消，状态同步写入
`jobs_db`，重启后 queued/running 任务会恢复入队。tick 是独立 service，不是
一次性 job。daemon 内部仍只有一个 job worker，但 tick、HTTP 查询和 job 共享
同一个 `ArchiveDb`。

读路径使用独立的 DuckDB reader connection 与 `read_mutex_`；写路径仍由
`ArchiveDb::mutex_` 串行化，因此“单 writer”边界不变。

tick ingest 与 query 分离：

```text
query:  [archive.http] bind/port/token         -> /v1/klines /v1/coverage ...
ingest: [archive.http].ingest_port/ingest_token -> /v1/ticks/ingest
UDS:    [archive.http].tick_socket              -> newline JSON
```

主 query 监听器默认拒绝 ingest（404）；node TickSink 应指向 ingest 端口或 UDS。
UDS 协议是一行 JSON 请求/响应，支持 `idempotency_key`。

内部模块：

- `src/archive/archive_job_store.h`：有界 job 队列 + SQLite journal；
- `src/archive/archive_job_runner.h`：一次性 update/backfill/derive/import/compact 执行器；
- `src/archive/archive_update_scheduler.h`：周期性 update job 生成器；
- `src/archive/archive_tick_service.h`：TQ tick service、采集协程和生命周期；
- `src/archive/archive_tick_writer.h`：tick 有界队列、批量落盘、UDS/HTTP 共用写入；
- `src/archive/archive_tick_socket.h`：本地 tick UDS JSON 服务；
- `src/archive/archive_service_registry.h`：`/v1/services` 统一注册表；
- `src/archive/archive_daemon.cpp`：bootstrap、HTTP 控制面和服务编排；
- `src/archive/archive_jobs.cpp`：backfill/update/derive 实际执行逻辑。

## 10. 当前实现状态

已实现；历史抓取/写入路径已通过真实 TQ 验证，服务/运维路径通过 /tmp 隔离集成测试：

- 持久化 TQ 历史连接（每 200 次请求主动重连），可续跑 backfill；
- DuckDB C API 的 RAII 包装（Result/Statement/Connection/Appender），append-only 版本化 upsert；
- K 线批量写入和 tick Parquet 临时表导入都使用 `duckdb_appender`，绕开长时间
  回填/周期 tick flush 中触发过的 `duckdb_execute_prepared`/`VectorCache` 崩溃路径；
- `history_complete`/`last_probe_ns` coverage 字段与本地预判；
- `archive_wait_tq_then_backfill.sh` 等待 TQ 历史 MD 连续两次探测成功后
  自动启动优先 backfill；
- backfill 的深度翻页统一走单 symbol 的批量 `set_chart` 分支，历史边界
  空页会快速收口，避免单合约 `fetch` 在 TQ 侧长时间挂起；
- 多合约 `set_chart(ins_list=...)` 的每日批量更新，按交易所分组避免 session 对齐错误；
- 1048 个活跃合约/主连/指数与 15 个周期规划；
- `10m/1M/3M/12M` 派生及测试；
- tick TQ service、node `ArchiveTickSink`、Parquet 分片写入和查询；
- archive HTTP 查询服务与 `/v1/ticks`、`/v1/ticks/ingest`；
- `ArchiveMdGateway`（archive 历史 adapter）、`HistoryRouter` 及 HTTP 集成测试；
- `tqsdk-archived` 配置驱动：HTTP 查询 + tick service + update scheduler；
- `tqsdk-archive-cli` daemon job queue（priority/progress/cancel、状态查询）；
- job SQLite journal、重启恢复、历史保留清理；
- tick ingest 独立端口/token、Unix Socket JSON、idempotency key；
- TickWriter 后台落盘/轮转、compact job 合并小文件；
- DuckDB query reader connection 与 write connection 分离；
- `/v1/services` 统一 service registry；
- 每日 systemd timer / 脚本模板：
  `scripts/archive_daily.sh`、`scripts/archive_backfill_all.sh`、
  `scripts/archive_priority_backfill.sh`、`scripts/archive_ticks_service.sh`、
  `deploy/systemd/tqsdk-archived.service`、
  `deploy/systemd/tqsdk-archive-daily.service`、
  `deploy/systemd/tqsdk-archive-daily.timer`。

实测数据限制（上游免费 MD 决定，不是归档 bug）：

- 1m 历史约 3.5 万根/合约，5m 约 1.4 万根/合约；不同合约可能不同；
- TQ `1M` 原生窗口不可用，已改为 1d 自然月派生；
- tick 无历史回填，只能从工具运行后开始采集。

尚未完成：

- 全市场 1048 个序列的完整历史下载尚未在本机跑完（命令、断点状态和脚本已
  就绪；单连接实测约 2 分钟/合约，全量预计数十小时，且 TQ 会周期性限流）。
  后台运行日志建议写到 `artifacts/archive_backfill.log`，中断后重跑
  `archive_backfill_all.sh` 即从 `series_state` 续跑；
- tick 按时间范围下推查询（当前仍是最新 N 条）；
- 历史 tick 回填（需要付费/其他数据源）；
- 物理拆分 query/ingest 进程：保持单 DuckDB writer，只做了单进程逻辑多 service，
  不为了“拆进程”引入多 writer 一致性问题。

`tqsdk-archived` 是唯一 DuckDB writer；tick 由 `/v1/services/tick` 管理，
K 线由 job 队列管理，不再需要为日更停止 tick 服务。systemd 单元通过
`archive_ticks_service.sh` 只启动 `tqsdk-archived -c config`。
