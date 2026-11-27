# 原生 Board v1 架构与数据归属

- 状态：v1 基础模块已落地，Desktop 业务 UI 尚未重写完成。
- 相关决策：[ADR-0001](../../docs/ADR-0001-NATIVE-AVALONIA.md)
- 相关计划：[NATIVE_POC.md](NATIVE_POC.md)
- 表格选型：[NATIVE_TABLE_SPIKE.md](NATIVE_TABLE_SPIKE.md)
- 插件系统提案：[NATIVE_PLUGINS.md](NATIVE_PLUGINS.md)

## 1. v1 范围

v1 只做期货交易核心：

- 自选与合约搜索；
- K 线、pane、指标、十字光标、缩放/平移；
- 账户、持仓、委托、成交；
- 下单、撤单、反手/平仓；
- 连接配置（node 地址、token、账号）；
- Linux 优先，代码路径保持 Windows/macOS 可移植。

期权、Ops、算法单、策略扫描、回测、F# DSL、第三方指标插件放到 v1 之后；
插件运行时与 ABI 方案见 [NATIVE_PLUGINS.md](NATIVE_PLUGINS.md)。

## 2. 项目边界

```text
TqSdk.Contracts
  ↑
  ├── TqSdk.MarketData.Client  (REST/WS 协议客户端)
  ├── TqSdk.Trading.Client     (交易 REST、TradingBook)
  ├── TqSdk.Cache              (SQLite 客户端缓存)
  └── TqSdk.Catalog            (目录 + 拼音/模糊搜索)
          ↑
      TqSdk.MarketData         (read-through repository)
          ↑
      TqSdk.Desktop            (Avalonia UI / MVVM + AppTheme 主题)
          ├── TqSdk.Chart.Avalonia → TqSdk.Chart.Skia → TqSdk.Chart.Core
          ├── TqSdk.Table (TableView 封装，主题由宿主注入)
          ├── TqSdk.Indicators (F#，独立)
          └── TqSdk.Supervisor (C# 子进程 supervisor)
```

硬性规则：

- `TqSdk.Indicators` 不引用 `TqSdk.Chart.Core`，也不引用 Avalonia/SkiaSharp；
- `TqSdk.Cache`、`TqSdk.Catalog`、`TqSdk.MarketData` 不引用 Avalonia；
- `TqSdk.Supervisor` 不引用 Avalonia，只通过事件/回调报告状态；
- `TqSdk.Table` 只依赖 Avalonia；不得引用业务 DTO/网络层，主题通过 `TableTheme` 注入；
- `TqSdk.Desktop` 负责 UI 线程调度、生命周期和组合；
- Desktop 的 UI 色值只允许出现在 `AppTheme.cs`，图表实际配色由 `AppTheme.Chart` 提供；
  XAML 通过 `{StaticResource Tq...}` 引用共享刷子，切换主题不重建窗口；
- 网络线程只写线程安全的数据结构，不直接操作控件；
- F# DSL 不在 v1，不把脚本执行引入 UI 线程。

## 3. 数据路径

### REST

```text
Desktop
  → TqSdk.MarketData.MarketDataRepository
      → LocalMarketCache (hit/fresh?)
      → TqSdkRestClient /kline, /catalog/instruments
      → LocalMarketCache (upsert)
```

### WebSocket

```text
node /stream
  → MarketStreamClient (JSON frames, reconnect, ping)
  → QuoteBook (field-level merge, null preserves previous)
  → UI sampler (16–250ms batch; no per-tick control binding)
  → chart last bar / quote header / positions
```

### 交易

v1 继续使用 node REST 下单/撤单/查询，WS 订阅 order/position/trade/account
主题做增量。交易状态机仍属于 node，不在客户端复制第二套订单状态机。

## 4. 缓存归属

用户确认：**node 缓存不在新架构中继续扩展，客户端负责自己的缓存。**

具体落地：

- native 客户端使用 `LocalMarketCache`（SQLite/WAL）；
- 缓存 K 线、合约目录和 meta；
- `MarketDataRepository` 采用 read-through：缓存完整且最新时直接返回，否则请求
  node 并 upsert；node 失败时返回旧缓存并标记 stale；
- 新鲜度先按宽口径中国期货交易时段判断：盘中要求最新 bar 在 2 个周期内，
  闭市/周末允许使用旧缓存；后续接入正式交易日历；
- cache 是 native 客户端的本地数据，不是多客户端共享缓存；
- 存档 Web 的现有 node 缓存路径保持不动，避免破坏已冻结的 Web 部署；
- 后续如需要离线模式，再单独定义 retention、限额和导出策略。

## 5. 合约搜索

- 启动时从 cache 加载完整目录（约 28k 活跃合约）；缺失/过期时用分页 REST
  刷新（node 单页上限 20,000）。
- `InstrumentSearchIndex` 在内存中构建：
  - 合约 ID / ins_id / product / product_name / name；
  - 中文名拼音全拼 + 首字母（TinyPinyin，MIT）；
  - 前缀、子串、编辑距离（短查询允许 1 个 typo，较长查询允许 2 个）；
  - 合约 ID 精确匹配 > 代码前缀 > 中文/拼音 > fuzzy；
  - 默认排除 expired；可按 exchange/class 过滤。
- 目标输入：`rb2701`、`SHFE.rb2701`、`螺纹`、`lwg`、`luowengang`、
  `rbb2701`。
- 索引构建/刷新在后台 Task 完成；UI 只读取不可变 snapshot。
- 实测真实 node 28,486 合约：首次刷新+索引约 2.2s；单次 `lwg2701` 查询约 9ms，
  `SHFE.rb2701` 依靠产品别名/拼音首字母排在第一位。

## 6. 指标

- `TqSdk.Indicators` 是独立 F# 项目；
- 已实现：SMA、EMA、BOLL、MACD、RSI、ATR、Donchian；
- warmup 用 `NaN`，和图表 series 的缺口语义一致；
- 内置指标和用户插件都通过独立 `TqSdk.IndicatorHost` 的 `IIndicatorPlugin` 加载；
- Desktop 只接收 host 的数值通道并转换成 `ChartSeries`，不直接引用指标数学；
- 源码导入使用 FCS 编译缓存；F# DSL 延后，语法先不锁。

## 7. 表格

- DataGrid 已弃用，v1 不采用；
- 使用 Avalonia 12 内置 `TableView`；
- 由 `TqSdk.Table` 封装（已实现）：
  - 点击表头三态排序（升序/降序/取消），稳定排序；
  - 列宽、显隐、排序列持久化到 `tables.json`（原子写入）；
  - 行双击 → 合约切换，右键菜单/行内操作按钮；
  - 活动/当前合约筛选，空态与行数统计；
  - 高频更新按内容去重，保留滚动位置与选中行；
  - 主题由宿主注入 `TableTheme`，与 AppTheme 共享刷子。
- 自研绘制表格只有在 TableView 无法满足后续需求时才启动。

## 8. Supervisor

- `TqSdk.Supervisor.ChildProcessSupervisor` 是 C# 版 Rust supervisor 替代；
- 负责启动/停止 node/gw、健康检查、重启、stdout/stderr 日志；
- 后续在 Desktop 启动时根据连接模式选择：
  - 本地模式：supervisor 启动 bundled node/gw；
  - 远端模式：不启动子进程，直接连接 URL；
- 健康检查使用 node `/healthz` 或 `/readyz`（按实际部署配置）。

## 9. Web 冻结约定

- 原有 Web UI 存档不动；
- 不修复 Web bug，除非会阻塞 native 迁移；
- 原生实现不依赖 Web 的 DOM/CSS/JS 运行时；
- 真实 node 联调时，native 与存档 Web 可以同时连接同一 node；缓存由各自负责。

## 10. 当前完成度

- [x] F# 指标库（独立项目，内置指标由 IndicatorHost 加载）
- [x] 指标插件契约/TIP1/UDS+命名管道/独立 host/源码导入
- [x] 客户端 SQLite 缓存
- [x] 合约目录 + 拼音/模糊搜索
- [x] read-through K 线 repository
- [x] C# supervisor
- [x] TableView 选型 Spike
- [x] `TqSdk.Table` 生产封装（排序/列宽/显隐/排序持久化/行操作/筛选）
- [x] Desktop 期货交易核心 UI（自选/搜索、图表、下单板、持仓/委托/成交）
- [x] 订单簿/分笔/工作区自定义页面/移仓/反手
- [x] 深/浅双主题与颜色集中管理
- [x] sim 下单闭环（买入/卖出/平仓/撤单/全撤/反手/移仓 API）
- [ ] 主终端固定布局迁移到 Dock 默认页面
- [ ] 真实账户验收（SimNow 实盘链路另见 docs/CTP.md）
- [ ] Release 性能/长稳
