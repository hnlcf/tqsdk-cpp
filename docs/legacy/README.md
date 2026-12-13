# 文档索引

先看 **[START_HERE.md](START_HERE.md)**：构建、配置、启动、远端 node 和已安装
目录都在这一页。

本目录只保留当前实现和维护入口。一次性 campaign 结果写入 `artifacts/`，不再
堆叠按日期命名的临时文档。

## 推荐阅读顺序

1. [START_HERE.md](START_HERE.md) — 我最该改哪个配置、怎么启动
2. [ARCHITECTURE.md](ARCHITECTURE.md) — 三进程拓扑和数据所有权
3. [CONFIG.md](CONFIG.md) — TOML 模型、IPC 组、include、auth/CORS
4. [OPERATIONS.md](OPERATIONS.md) — 构建、运行、诊断
5. [PROTOCOLS.md](PROTOCOLS.md) — REST/WS/IPC 协议
6. [../board/docs/DATA_FLOW.md](../board/docs/DATA_FLOW.md) — Board 的 REST/WS/Rust bridge 数据图

## 架构与协议

| 文档 | 内容 |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | 进程拓扑、分层、数据所有权、线程模型 |
| [MODULES.md](MODULES.md) | 模块职责、关键文件和依赖方向 |
| [../src/README.md](../src/README.md) | 源码所有权、组件库和依赖方向 |
| [FLOWS.md](FLOWS.md) | 行情/交易/订阅/重连信息流 |
| [STATE_MACHINES.md](STATE_MACHINES.md) | 进程、连接、订单、交易日状态机 |
| [PROTOCOLS.md](PROTOCOLS.md) | IPC 帧、REST、WebSocket 协议 |
| [CONTRACTS.md](CONTRACTS.md) | Phase 0 契约清册：REST/WS/IPC/config/DB/serialization |
| [RUST_MIGRATION_PHASE0.md](RUST_MIGRATION_PHASE0.md) | Rust 迁移 Phase 0：冻结、golden corpus、差分骨架 |
| [IPC_TLS.md](IPC_TLS.md) | TCP TLS/mTLS、证书和跨机 IPC 安全 |
| [ERROR_HANDLING.md](ERROR_HANDLING.md) | `std::expected`、错误边界、异常隔离和日志 |
| [TQ_PROTOCOL.md](TQ_PROTOCOL.md) | TQ OTG aid、消息结构、TqTdGateway |
| [TQ_AUTH.md](TQ_AUTH.md) | 快期账户认证、token 和动态 URL |

## 构建、部署与运维

| 文档 | 内容 |
|---|---|
| [START_HERE.md](START_HERE.md) | 构建/配置/启动总入口 |
| [OPERATIONS.md](OPERATIONS.md) | 依赖、构建、启动、健康检查、诊断 |
| [CONFIG.md](CONFIG.md) | 配置模型、IPC 组、serve/cache、auth/CORS、include |
| [DEPLOYMENT.md](DEPLOYMENT.md) | TLS、token 认证、systemd、日志脱敏和审计 |
| [PACKAGING.md](PACKAGING.md) | `/opt/tqsdk-cpp`、`/opt/tqsdk-board`、DEB/RPM/TGZ/AppImage |
| [CONTAINERS.md](CONTAINERS.md) | Docker/Podman 镜像 |
| [CI.md](CI.md) | CI、sanitizer、短 soak 和回归门禁 |
| [FUZZ_TESTING.md](FUZZ_TESTING.md) | TIP1/清单/策略输入等确定性 fuzz 与边界测试 |
| [MULTI_ACCOUNT_CLIENT.md](MULTI_ACCOUNT_CLIENT.md) | 客户端多账户、CTP 结算单与银期转账实现与验收状态 |
| [SOAK_PERF.md](SOAK_PERF.md) | 长稳工具、通过标准、CTP session soak |
| [PERFORMANCE_BASELINE.md](PERFORMANCE_BASELINE.md) | HTTP/WS/WASM 可重复性能基线 |
| [RELEASE_0.5.1.md](RELEASE_0.5.1.md) | 当前 0.5.1 hotfix：CTP 结算单 GB18030→UTF-8 |
| [RELEASE_0.5.0.md](RELEASE_0.5.0.md) | 0.5.0 release 说明（原生客户端/交易闭环） |
| [RELEASE_0.4.1.md](RELEASE_0.4.1.md) | 历史 0.4.1 release 说明 |
| [RELEASE_0.4.0.md](RELEASE_0.4.0.md) | 历史 0.4.0 release 说明 |

## 交易、CTP 与验收

| 文档 | 内容 |
|---|---|
| [CTP.md](CTP.md) | CTP 接入、报单映射、SHFE 规则、查询和节假日 |
| [SIMNOW_ACCEPTANCE.md](SIMNOW_ACCEPTANCE.md) | 单账户 SimNow/CTP 验收 |
| [SIMNOW_DUAL_ACCOUNT.md](SIMNOW_DUAL_ACCOUNT.md) | 双 SimNow 账户进程级验收 |
| [MULTI_ACCOUNT_ACCEPTANCE.md](MULTI_ACCOUNT_ACCEPTANCE.md) | 双 Sim 网关多账户验收 |
| [MULTI_ACCOUNT_BACKTEST.md](MULTI_ACCOUNT_BACKTEST.md) | 多账户门面与 bar 回测 |
| [ORDER_TASKS.md](ORDER_TASKS.md) | `TargetPosTask` / `InsertOrderTask` |
| [ALGO_ORDERS.md](ALGO_ORDERS.md) | 冰山/高效冰山/TWAP 算法任务与 REST |
| [RISK_CONTROL.md](RISK_CONTROL.md) | `RiskManager` 和风控规则 |
| [TRADING_STATUS.md](TRADING_STATUS.md) | 交易状态与动态 MD/TD URL |

## 数据、合约与期权

| 文档 | 内容 |
|---|---|
| [CONSTANTS.md](CONSTANTS.md) | 跨模块默认值、容量和协议上限 |
| [INSTRUMENTS.md](INSTRUMENTS.md) | 标准合约目录 |
| [KLINE_CACHE.md](KLINE_CACHE.md) | SQLite K 线缓存 |
| [ARCHIVE.md](ARCHIVE.md) | 全量历史归档：DuckDB K 线 + Parquet tick + 只读 gateway |
| [CONTINUOUS_CONTRACTS.md](CONTINUOUS_CONTRACTS.md) | KQ 主连/指数与 1d 复权 |
| [TICK_DATA.md](TICK_DATA.md) | Tick / DataSeries / DataDownloader |
| [OPTION_ANALYTICS.md](OPTION_ANALYTICS.md) | 期权 ATM、Black-Scholes、Greeks |

## TQSDK Board 前端

前端源码和构建全部在 `board/`。系统文档不再复制一份前端说明。

| 文档 | 内容 |
|---|---|
| [../board/README.md](../board/README.md) | 工作区目录和 pnpm 命令 |
| [../board/docs/FRONTEND.md](../board/docs/FRONTEND.md) | 功能、构建、持久化、测试 |
| [../board/docs/DATA_FLOW.md](../board/docs/DATA_FLOW.md) | 浏览器/桌面/远端 node 数据流（含图） |
| [../board/docs/DESKTOP.md](../board/docs/DESKTOP.md) | Tauri、sidecar、token/CORS、桌面打包 |
| [../board/docs/EXTENSIONS.md](../board/docs/EXTENSIONS.md) | TQW1/TQW2、manifest、wasmtime 沙箱、签名 |
| [../board/docs/NATIVE_PLUGINS.md](../board/docs/NATIVE_PLUGINS.md) | 原生插件系统提案：.NET/F# 指标 host、IPC、插件边界 |
| [../board/docs/STRATEGY_PLUGINS.md](../board/docs/STRATEGY_PLUGINS.md) | 原生策略插件 v1：契约、事件/意图、安装与安全边界 |
| [../board/docs/NATIVE_POC.md](../board/docs/NATIVE_POC.md) | Avalonia 原生重写 PoC 计划、通过标准、实测 |
| [../board/docs/NATIVE_ARCHITECTURE.md](../board/docs/NATIVE_ARCHITECTURE.md) | v1 项目边界、客户端缓存/搜索、supervisor、数据归属 |
| [../board/docs/NATIVE_TABLE_SPIKE.md](../board/docs/NATIVE_TABLE_SPIKE.md) | DataGrid/TableView 虚拟表格验证与选型 |
| [../board/docs/NATIVE_WORKSPACE.md](../board/docs/NATIVE_WORKSPACE.md) | 自定义页面/组件布局、交易表、双主题、Dock.Avalonia 存储 |
| [../board/docs/NATIVE_CODE_MAP.md](../board/docs/NATIVE_CODE_MAP.md) | 原生客户端代码地图、关键方法索引、日志与排查指南 |
| [../board/docs/NATIVE_LAYOUT.md](../board/docs/NATIVE_LAYOUT.md) | 自研 TqSdk.Layout 递归 Panel/Split 页面布局抽象 |
| [ADR-0001-NATIVE-AVALONIA.md](ADR-0001-NATIVE-AVALONIA.md) | 原生 Avalonia + 自绘 SkiaSharp + F# 指标决策 |
| [ADR-0002-PLUGIN-CONTRACTS.md](ADR-0002-PLUGIN-CONTRACTS.md) | 指标/策略插件契约 v1、语言策略、信任与隔离边界 |
| [../board/docs/INDICATORS.md](../board/docs/INDICATORS.md) | WASM 指标 ABI、Manifest、SDK 和 Worker |

## 策略、回测与 Python

| 文档 | 内容 |
|---|---|
| [STRATEGY_EMA60_DONCHIAN.md](STRATEGY_EMA60_DONCHIAN.md) | EMA60 + Donchian22 + ATR 策略 |
| [DAILY_STRATEGY_BACKTEST.md](DAILY_STRATEGY_BACKTEST.md) | 2016-2026 日线正式回测报告 |
| [DAILY_BACKTEST_DATA.md](DAILY_BACKTEST_DATA.md) | 回测数据源、过滤和方法 |
| [PYTHON_BACKTEST.md](PYTHON_BACKTEST.md) | Python 调用 C++ BacktestEngine |
| [PYTHON_LIVE_TRADING.md](PYTHON_LIVE_TRADING.md) | Python 实时策略 -> node REST |
| [PYTHON_LIBRARY.md](PYTHON_LIBRARY.md) | `tqsdk_py` 策略库 |
| [PYTHON_PACKAGING.md](PYTHON_PACKAGING.md) | uv、wheel 和 native 打包 |

## 计划

- [ROADMAP.md](ROADMAP.md)

文档更新原则：协议或行为变更先改 canonical doc，再改专题文档；一次性验收结果
写入 `artifacts/` 或对应维护页的“当前状态”小节。
