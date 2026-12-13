# 配置模型

配置模型按角色拆分：

```text
include/tqsdk/config/common.h         共享 IPC/行情/交易引擎配置
include/tqsdk/config/gateway_model.h  gw 配置（CTP、TqAuth、runtime）
include/tqsdk/config/node_model.h     node 配置（serve/cache/accounts/audit）
include/tqsdk/config/model.h          兼容聚合入口
```

加载器在 `include/tqsdk/config/parse.h`、`include/tqsdk/node/config/node_engine_factory.h`。
不再保留旧的 `TqApiConfig`、`GwConfig` 三套重复结构，也不再兼容旧
`[listen]`、node `[md]/[td] remote` 或 `gw_host/gw_port` 配置。

## 1. 三层模型

```text
IpcConfig       一组 gw/node IPC 交互
EngineConfig    运行时引擎：ipc + md + td（不含柜台叶子配置）
GatewayConfig   gw：engine + ctp + tq_auth + runtime
NodeConfig      node：accounts + serve + cache + audit + runtime
```

- `EngineConfig` 是 `make_tqapi()` 的输入，不是独立配置文件入口；
- `GatewayConfig` 和 `NodeConfig` 才是 gw/node 的 app 配置；
- `model.h` 只做兼容聚合；新代码按角色 include，避免 node 间接依赖 CTP 配置；
- 实现类自己的 `Config` 只作为叶子类型组合，不再散落在入口解析代码里。

## 2. 启动与目录

```bash
./build-ui/tqsdk-gw   -c config
./build-ui/tqsdk-node -c config
```

```text
config/
├── gw.toml
├── node.toml
├── ipc/
│   ├── gw-a.toml
│   └── gw-b.toml
└── shared/
    ├── tq.toml
    ├── tq_md.toml
    ├── ctp.toml
    ├── sim.toml
    └── cache.toml
```

## 3. IPC 组

`config/ipc/<key>.toml` 只描述一组 gw/node 交互。当前格式使用
`[ipc.<key>]`（同时兼容历史 `[ipc]` fragment）：

```toml
[ipc.gw-a]
name = "gw-a"
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
# UDS：
# transport = "uds"
# socket = "/tmp/tqsdk-gw-a.sock"
encoding = "msgpack"
handshake_timeout_ms = 5000
heartbeat_interval_ms = 5000
heartbeat_timeout_ms = 15000
```

gw 选一组：

```toml
[gateway]
ipc = "gw-a"
```

node 每个账户选一组：

```toml
primary_account = "default"

[[accounts]]
id = "default"
ipc = "gw-a"

[[accounts]]
id = "b"
ipc = "gw-b"
```

node 不配置 md/td，每个账户固定构造 Remote MD + Remote TD；两者共用该 IPC 组。

TCP 默认使用 MessagePack；跨机 TCP 必须启用 mTLS，配置与证书见
[IPC_TLS.md](IPC_TLS.md)。

也支持入口内联组字典；`config/gw.toml` 和 `config/node.toml` 默认使用这种
与 `run/live` 生成文件一致的形式：

```toml
[gateway]
ipc = "gw-a"

[ipc.gw-a]
transport = "tcp"
tcp_host = "127.0.0.1"
tcp_port = 4321
```

## 4. gw 配置

```toml
[gateway]
ipc = "gw-a"

[include]
files = ["shared/tq.toml", "shared/tq_md.toml", "shared/ctp.toml", "shared/sim.toml"]

[md]
kind = "tq"

[td]
kind = "sim"
```

网关叶子配置统一嵌套：

```toml
[md.tq]
host = "free-openmd.shinnytech.com"
port = "443"
path = "/t/md/front/mobile"
auto_url = false

[td.tq]
broker_name = "simnow"
account_id = "..."
password = "..."
broker_id = ""
front_url = ""
td_url = ""
account_key = ""

[td.sim]
initial_balance = 1000000.0
[td.sim.specs."SHFE.rb2610"]
volume_multiple = 10.0
price_tick = 1.0
margin_rate = 0.1
[td.sim.last_prices]
"SHFE.rb2610" = 3800.0

[ctp]
# 字段和 CtpConfig 一致
```

## 5. node 配置

`serve` 和 `cache` 是聚合 section：

```toml
[serve]
bind = "127.0.0.1"
port = 18081
symbols = ["SHFE.rb2701"]

[serve.auth]
enabled = false              # 本机开发可关闭；跨机必须开启
token_env = "TQSDK_SERVE_TOKEN"
allow_query_token = true     # Board/浏览器 WebSocket 用 query token
exempt_healthz = true
allowed_origins = [
    "http://127.0.0.1:5173",
    "https://board.example.com",
    "tauri://localhost",
    "http://tauri.localhost",
]

[serve.ws]
path = "/stream"
heartbeat_interval_ms = 30000
max_clients = 256
max_queue = 1024
coalesce_ms = 10
# 默认 binary MessagePack；客户端可用 ?encoding=json 覆盖
binary = false

# 历史 K 线路由；配置 archive_endpoint 后 node 走 archive-first。
[history]
# archive_endpoint = "http://127.0.0.1:18093"
# archive_token = ""
archive_first = true
tq_fallback = true

# 可选：把 node 实时 tick 批量转发给 archive。
[tick_sink]
enabled = false
endpoint = "http://127.0.0.1:18094"
# token = ""
batch_size = 500
flush_interval_ms = 1000
max_queue = 200000

[cache]
file = "market_cache.sqlite3"

[cache.instruments]
enabled = true
file = "symbol.json"
refresh_interval_sec = 21600
initial_delay_sec = 60

[cache.kline]
enabled = true
max_bars_per_series = 50000
flush_interval_ms = 250
max_pending_bars = 50000
fresh_after_sec = 900

[cache.tick]
enabled = false
max_ticks_per_series = 200000

[cache.continuous]
enabled = true
file = "continuous_table.json"
refresh_interval_sec = 86400
```

`[cache].file` 是 kline/tick 的默认共享 SQLite 文件；`[cache.kline].file` 或
`[cache.tick].file` 显式设置时才覆盖。

### 5.1 跨机/远端 node

只需要 Board 远程连接 node 时：

1. node 的 `[serve].bind` 改为可被 Board 访问的地址；
2. 启用 `[serve.auth]`，token 从环境变量注入；
3. 把 Board 页面的准确 origin 加入 `allowed_origins`；
4. 防火墙放行 node 端口，最好只通过 TLS 反向代理暴露；
5. 保证反向代理保留 `Upgrade`/`Connection` 到 `/stream`。

Board 侧：

```bash
# 桌面
TQSDK_NODE_URL=http://node-host:18081 TQSDK_NODE_TOKEN='<token>' /opt/tqsdk-board/bin/tqsdk-board

# 浏览器开发
VITE_PROXY_TARGET=http://node-host:18081 pnpm --dir board dev
```

桌面 UI 顶栏「节点」保存后会写 `connection.json`；浏览器保存到 localStorage。
数据路径见 [../board/docs/DATA_FLOW.md](../board/docs/DATA_FLOW.md)。

### 5.2 安装包配置位置

服务器包安装后配置在 `/etc/tqsdk/`，程序在
`/opt/tqsdk-cpp/bin/`，静态前端在 `/opt/tqsdk-board/web/`：

```bash
sudoedit /etc/tqsdk/gw.toml
sudoedit /etc/tqsdk/node.toml
sudoedit /etc/tqsdk/tqsdk.env
sudo systemctl restart tqsdk.target
```

## 6. 配置归属

| 配置 | 文件/入口 |
|---|---|
| IPC name/transport/endpoint/超时 | `ipc/<key>.toml` 或入口内联 `[ipc.<key>]` |
| gw 监听、真实网关选择 | `gw.toml` + `[gateway].ipc` |
| node 账户/IPC 选择 | `node.toml` + `[[accounts]]` |
| node 实时 tick 转发 archive | `node.toml` + `[tick_sink]` |
| node archive-first 历史 | `node.toml` + `[history]` |
| TQ MD endpoint | `shared/tq_md.toml` | gw only |
| TQ TD/TqAuth | `shared/tq.toml` | 仅 gw；node 通过 IPC auth service 取快照 |
| CTP | `shared/ctp.toml` |
| Sim 规格/初始价格 | `shared/sim.toml` |
| serve/audit/runtime | `node.toml` |
| 合约目录、K线/tick/主连缓存 | `shared/cache.toml` |

## 7. include

- 路径相对于当前文件；
- 后面的 include 覆盖前面的；
- 入口文件最后合并；
- table 递归合并，标量和数组替换；
- 禁止循环，最大深度 32；
- 缺失 include 返回 `file_io`，语法错误返回 `parse`。

## 8. 本地凭据

```bash
cp -a config config.local
chmod 600 config.local/shared/tq.toml config.local/shared/ctp.toml
./build-ui/tqsdk-gw -c config.local
./build-ui/tqsdk-node -c config.local
```

`config.local/` 已 gitignore。不要使用 `cp -a config config.local` 后直接把
包含真实凭据的 `*.real.toml` 打进包；发布脚本和 CMake install 都会排除
`*.real.toml`，并保留 `.real.toml` 仅用于本地运行。

## 9. TqAuth 服务

TqAuth 只在 gw 进程持有。gw 的 `GatewayHost` 拥有 md/td 和 auth service：

```text
GatewayHost
  ├─ MarketDataGateway
  ├─ TradingGateway
  └─ GatewayServiceRegistry
       └─ TqAuthService
```

node 通过同一 IPC 连接调用 `auth::snapshot`，得到**不含 Bearer token**的公开快照：

```text
enabled / logged_in / user_agent / auth_id / expire_days / last_error
```

只有需要下载合约目录时，node 才显式调用：

```text
auth::catalog_token { purpose = "instrument_catalog" }
```

gateway 侧 `allow_catalog_token=false` 可关闭该能力；关闭后目录下载不带
Bearer，但认证快照仍正常工作。node 不需要账号密码，也不创建 TqAuth；
node 配置中出现 `[tq_auth]` 会直接报 `invalid_value`。

## 10. TCP TLS

跨机 TCP 必须使用 mTLS；UDS 不需要 TLS。规则、证书配置和测试见
[IPC_TLS.md](IPC_TLS.md)。

## 11. 验证

```bash
ctest --test-dir build-ui -R 'TqApiConfigTest|TqApiFactoryTest|ConfigPublishRegression' --output-on-failure
```

`tqsdk-gw/node -c <config> --check-config` 可在不启动服务的情况下验证配置；
`scripts/run_live.sh --generate-only` 可只生成配置而不启动 CTP。

覆盖 IPC 组文件/内联组、嵌套 md/td、node serve/cache、include 优先级/循环、
TQ broker_name 和 Remote 引擎构造。

## 12. archive 关键配置

- `[archive.http] bind/port/token`：query 监听；
- `ingest_enabled/ingest_bind/ingest_port/ingest_token`：tick ingest 独立监听和 token；
- `tick_socket/tick_socket_enabled`：本地 UDS JSON ingest；
- `[archive.daemon] jobs_db/job_retention_days/max_queued_jobs`：job SQLite journal 和保留；
- `[archive.tick] writer_flush_ms/rotation_bytes`：TickWriter 落盘和轮转；
- `compact` 是 job，不是 daemon 启动参数：`tqsdk-archive-cli -c ... compact`。
