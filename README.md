# TqSdk C++

C++23 期货数据与交易基础设施：`tqsdk-gw` 接入 Tq/CTP/Sim，`tqsdk-node`
提供 REST/WebSocket，TQSDK Board 是独立的 Web/桌面工作站。

> **第一次上手先看 [docs/START_HERE.md](docs/START_HERE.md)。** 那里按“构建 → 改哪个配置 → 怎么启动”组织，不再需要在多个文档间拼命令。

## 快速开始

```bash
# C++：测试构建（本机 CMakeUserPresets 使用 linux-default / linux-dev）
cmake --preset linux-default
cmake --build --preset linux-dev
ctest --test-dir build --output-on-failure -E PythonTests

# Board：安装、检查、构建
pnpm --dir board install
pnpm --dir board typecheck
pnpm --dir board test
pnpm --dir board build

# 本地 Sim 后端（两个终端保持运行）
./build/tqsdk-gw -c config
./build/tqsdk-node -c config

# 浏览器开发（/api 代理到 node:18081）
pnpm --dir board dev
# 打开 http://127.0.0.1:5173
```

CTP live：

```bash
cp config/live.local.env.example config/live.local.env
chmod 600 config/live.local.env
$EDITOR config/live.local.env
./scripts/run_web.sh --build
```

桌面：

```bash
pnpm --dir board desktop:dev
./scripts/package_desktop.sh --build-dir build
```

## 进程拓扑

```text
Tq 行情 / CTP TD / Sim TD
            │
            ▼
     tqsdk-gw（接入进程）
     ├─ GatewayHost(md/td + auth service)
     ├─ 唯一 TqAuth / CTP 账号
     └─ IPC server + seq/replay
            │  IPC（UDS/TCP，帧 + seq + resume）
            ▼
    tqsdk-node（数据与 API 进程）
     ├─ RemoteMd / RemoteTd / RemoteAuthService
     ├─ TqApi facade / MarketDataSession + DataManager + DiffMerge / TqTradingService
     ├─ InstrumentCatalog / KlineStore / option
     └─ HTTP REST + WebSocket /stream
            │  REST + WS
            ▼
    TQSDK Board（浏览器或 Tauri）
     桌面端 REST 经 Rust bridge，WS 直连
```

gw、node、Board 可以分别部署在不同机器。Board 只依赖 node 的 HTTP/WS 地址。
数据路径和三种部署方式的图见 [board/docs/DATA_FLOW.md](board/docs/DATA_FLOW.md)。

## 仓库结构

```text
apps/                    gw_main.cpp / node_main.cpp
include/tqsdk/           C++ 公共头文件
src/                     C++ 实现
config/                  TOML 配置示例
sql/                     C++ 后端与 C# 客户端共享 SQL 源
tools/                   构建/代码生成工具
deploy/                  systemd / nginx / Caddy / 容器 / 包模板
board/                   TQSDK Board 前端工作区
  apps/web/              SolidJS Web UI（tqsdk-board）
  apps/desktop/          Tauri 2 桌面壳（tqsdk-board-desktop）
  extensions/            指标 SDK、插件、Rust wasmtime host
  docs/                  前端/桌面/数据流/指标文档
docs/                    系统文档（从这里开始：START_HERE.md）
scripts/                 构建、启动、验收、打包
tests/                   GTest / E2E / fuzz
```

## 配置与启动

- 配置模型、include、IPC 组、auth/CORS： [docs/CONFIG.md](docs/CONFIG.md)
- 构建、live、健康检查、诊断： [docs/OPERATIONS.md](docs/OPERATIONS.md)
- 远端 node 与桌面连接： [docs/START_HERE.md](docs/START_HERE.md) 第 4.4 节
- Board 功能、持久化、测试： [board/docs/FRONTEND.md](board/docs/FRONTEND.md)

手工启动时 `-c` 可以指向 TOML 文件或目录：

```bash
./build/tqsdk-gw -c config
./build/tqsdk-node -c config
```

默认 node：`http://127.0.0.1:18081`，WS：`ws://127.0.0.1:18081/stream`。

### 历史归档

`tqsdk-archived` 是唯一持有 DuckDB 的长期 daemon，维护 K 线 + Parquet tick，
并通过 HTTP 供 node 查询历史；gw 只接实时上游，不打开 `archive.duckdb`。
`tqsdk-archive-cli` 负责启动/停止 daemon、提交任务和查询。

```bash
cp config/archive.toml.example config/archive.toml
./build/tqsdk-archive-cli -c config/archive.toml start
./build/tqsdk-archive-cli -c config/archive.toml status
./build/tqsdk-archive-cli -c config/archive.toml tick start
./build/tqsdk-archive-cli -c config/archive.toml tick stop
./build/tqsdk-archive-cli -c config/archive.toml backfill --all
./build/tqsdk-archive-cli -c config/archive.toml update --all
./build/tqsdk-archive-cli -c config/archive.toml derive --all
./build/tqsdk-archive-cli -c config/archive.toml stop
```

完整说明和 systemd 定时器见 [docs/ARCHIVE.md](docs/ARCHIVE.md)。

## 打包目录

C++ 运行时和 Board 分开安装：

```text
/opt/tqsdk-cpp/
  bin/tqsdk-gw
  bin/tqsdk-node
  bin/tqsdk-archived
  bin/tqsdk-archive-cli
  share/tqsdk/scripts/        archive 定时/守护脚本
  lib/*.so
  include/tqsdk/
  lib/cmake/tqsdk/
  share/doc/tqsdk/
/opt/tqsdk-board/
  web/                      生产静态前端
  docs/                     Board 文档
  bin/tqsdk-board           桌面版（桌面包）
  lib/tqsdk-board/resources 桌面 sidecar/配置/扩展
/etc/tqsdk/                 gw.toml, node.toml, shared/, tqsdk.env
```

服务器包由 `./scripts/package_release.sh` 生成，桌面包由
`./scripts/package_desktop.sh` 生成（DEB/RPM，可选 AppImage）。详见
[docs/PACKAGING.md](docs/PACKAGING.md)。

## 已实现能力

- Tq 行情、CTP 真实交易、Sim 本地撮合；两进程 IPC + 跨机 TLS/mTLS；
- node REST、WebSocket diff、多账户、组合权益、期权分析、缓存；
- Board：交易终端、期货列表、期权链、运维页、多窗口/网格、WASM 指标；
- Board 行情按字段合并稀疏 diff，K 线 WASM pane/图例布局稳定，自选列对齐；
  委托/成交表第一列为完整 datetime，固定列宽且长状态省略；虚拟行高与窗口化常量一致，
  滚动到底部时不再横向或纵向抖动；持仓/委托/成交表各列可点击排序，排序方向刷新后保持；
  选中合约有持仓时在 K 线开仓均价画虚线并在左上角标注手数/浮盈，标签节点在 tick 间保持稳定；
  下单提供点击/成功/失败音效与顶部淡出气泡，并提示 CTP 异步拒单；
- Board K 线左拖历史分页：node 先读 SQLite，缓存不足时经 HistoryRouter
  查询 archive；archive 未覆盖时再经 `md_history` 回退 TQ 历史窗口，主图/网格自动续页并保持可视区；
- Board 算法下单：冰山下单、高效冰山、定时拆单，`AlgoOrderTask` 驱动真实子单；
- Board 支持本地 sidecar、浏览器反代、远端 node URL+token；
- Tauri 桌面：sidecar 托管、随机 token、REST bridge、wasmtime 扩展；
- CTP 报单映射、FAK/FOK、TargetPosTask、RiskManager、验收/soak 工具；
- Python `tqsdk_py`、C++ BacktestEngine C ABI、日线/多账户回测；
- 独立历史归档：1048 个活跃/主连/指数序列、15 个周期、DuckDB K 线 + Parquet tick；
- archive job 状态存 SQLite、tick writer 支持轮转/compact，query 与 ingest 独立端口/token；
- node live tick 可通过 `[tick_sink]` 批量 HTTP/UDS 转发到 archive，archive 也支持独立 TQ tick service；
- tick `/v1/ticks` 查询先按 symbol 交易所分区和最新 512 个 shard 快查，不足时回退全交易所；
  本机活跃合约 `--limit 10` 从约 11.3 秒降到 0.16–0.18 秒；
- systemd/Caddy/nginx/容器/DEB/RPM/TGZ 部署模板。

## 状态与测试

- C++：440 项无失败（438 通过，2 项 TqMdNetwork 网络测试按环境跳过）；
- Board：Vitest 101/101，Playwright 15/15（含 1440×900、HiDPI、窄窗口、布局菜单、
  右栏/交易面板高度拖动、T 型报价逐行对齐、算法弹窗、期权联动、左拖历史分页、
  三张交易表排序/排序持久化与固定行高）；
  typecheck/build 通过；
- sanitizers：ASan/UBSan C++ 440/440 + PythonTests 1/1；TSan C++ 440/440 +
  PythonTests 1/1；`GatewayProcessShutdown` 仍属环境敏感情形，偶发端口 30 秒
  超时时单独重跑可通过；
- Rust：扩展 host 单测 + clippy；Tauri 单测 + clippy；
- 桌面：Debian/RPM 自定义布局构建（`/opt/tqsdk-board`）；
- CTP 7 天 soak 仍在 `artifacts/ctp_week_045/` 执行，未完成前不宣称连续周通过；
- CTP 行权/询价/组合保证金尚未接通，Board 不会用本地模拟冒充柜面能力。

完整计划见 [docs/ROADMAP.md](docs/ROADMAP.md)。

## 安全

不要提交：

```text
config/live.local.env
config/*.env
config.local/
config/pki/
config/shared/*.real.toml
run/live/
brokers.json
auth_codes.txt
symbol.json / latest.json
kline_cache.sqlite3
artifacts/
```

远端 node 必须设置 token 并显式配置 `allowed_origins`；不要把 token 提交到仓库。
Socket/HTTP 安全细节见 [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)。

## 文档

- 总入口：[docs/START_HERE.md](docs/START_HERE.md)
- 索引：[docs/README.md](docs/README.md)
- 架构：[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- Board：[board/README.md](board/README.md)
- 数据流：[board/docs/DATA_FLOW.md](board/docs/DATA_FLOW.md)

## License / 致谢

本项目是 TqSdk 设计思想在 C++/Boost.Asio 上的独立实现，不复刻 Python 运行时。
CTP 头文件和动态库由使用者按柜台 SDK 许可放置。Roboto 使用 Apache-2.0；
SimSun 是专有字体，分发前请确认授权，见
[board/apps/web/public/fonts/README.md](board/apps/web/public/fonts/README.md)。
