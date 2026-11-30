# 原生客户端代码地图与调试指南

> 面向第一次阅读 `board/native` 的开发者。
> 先读本文，再按“关键方法索引”跳转；不要再从 3,000 行的 MainWindow 逐行猜。
>
> 相关文档：
> [NATIVE_ARCHITECTURE.md](NATIVE_ARCHITECTURE.md)（边界规则）、
> [NATIVE_WORKSPACE.md](NATIVE_WORKSPACE.md)（页面/自研布局历史）、
> [NATIVE_POC.md](NATIVE_POC.md)（验收标准）。

## 1. 五分钟看懂项目

```text
board/native/
├── src/TqSdk.Contracts/          REST/WS DTO，所有协议类型只在这里定义
├── src/TqSdk.MarketData.Client/  HTTP + WebSocket + QuoteBook（无 UI 依赖）
├── src/TqSdk.Trading.Client/     HTTP 交易 + TradingBook（无 UI 依赖）
├── src/TqSdk.Cache/              SQLite 客户端缓存
├── src/TqSdk.Catalog/            28k 合约目录 + 中文/拼音/typo 搜索
├── src/TqSdk.MarketData/         read-through K 线/目录仓库
├── src/TqSdk.Indicators/         独立 F# 指标数学库（EMA/MA/BOLL/MACD/RSI/ATR/Donchian）
├── src/TqSdk.Indicator.Contracts/ 插件 SDK：接口/Bar/描述符/API 版本
├── src/TqSdk.Host.Contracts/     TIP1 帧/二进制、UDS/命名管道、插件清单、编译 DTO
├── src/TqSdk.Indicators.BuiltIn/  内置指标 F# 插件，走统一 IIndicatorPlugin
├── src/TqSdk.IndicatorHost/      独立 .NET host：插件发现、AssemblyLoadContext、TIP1 server
├── src/TqSdk.IndicatorHost.Client/ Desktop 侧 host 进程、IPC、FCS 编译进程启动
├── src/TqSdk.Indicator.Compiler/ FCS 源码编译、内容哈希缓存、DLL 安装
├── src/TqSdk.Supervisor/         C# 子进程 supervisor
├── src/TqSdk.Accounts/           AES-GCM 账户保险箱 + 每账户 gateway supervisor
├── src/TqSdk.Chart.Core/         纯图表模型/坐标/布局，无 Avalonia/Skia
├── src/TqSdk.Chart.Skia/         只负责 SKCanvas 绘制
├── src/TqSdk.Chart.Avalonia/     TqChartControl：输入、视口、CustomDrawOperation
├── src/TqSdk.Table/              TableView 封装：排序、列宽/显隐/排序持久化、筛选
└── src/TqSdk.Desktop/            Avalonia 桌面壳：主窗口、工作区、主题、页面
```

**先看这几个文件：**

1. `App.axaml.cs`：主题资源在 `MainWindow` 创建前初始化；
2. `MainWindow.axaml.cs`：所有数据流的总装配点（先看 `LoadAsync`）；
3. `TqChartControl.cs` → `TqChartRenderer.cs`：图表输入与绘制；
4. `WorkspaceWindow.axaml.cs` + `WorkspaceComponentFactory.cs`：自定义页面；
5. `TradingTableView.cs` + `TableLayoutStore.cs`：交易表；
6. `AppTheme.cs`：客户端唯一颜色来源；
7. `MainWindow.Indicators.cs` + `TqSdk.IndicatorHost`：指标插件生命周期和 IPC。

## 2. 启动流程

```text
Program.Main
  ├── AppLog 安装未处理异常/Task 异常钩子
  └── AppBuilder.StartWithClassicDesktopLifetime
        └── App.OnFrameworkInitializationCompleted
              ├── AppTheme.Initialize()
              │     ├── 注册 Tq* 共享 SolidColorBrush
              │     ├── 读取 TQSDK_THEME / ui.json
              │     └── 设置 Fluent RequestedThemeVariant
              └── new MainWindow()
                    └── Opened → LoadAsync()
                          ├── 创建 TqSdkRestClient / TqSdkTradingClient / LocalMarketCache
                          ├── CatalogRepository.InitializeAsync()（Task.Run，不阻塞 UI）
                          ├── LoadTradingAsync()（/accounts 发现 + 账户/持仓/委托/成交快照）
                          ├── LoadChartAsync()（首屏 K 线）
                          └── StartStream()
```

关键点：

- **不存在随机合成 K 线兜底**。加载失败时图表留空，`DataSourceText` 显示“离线”，
  具体异常在 `StatusText` 和日志中；`DataSourceText` 只会是
  `实时 / 缓存 / 离线 / 连接中`。
- REST/WS 解析线程只写线程安全状态；UI 定时器（250ms）采样后更新控件。
- 网络异常不会抛出到 Avalonia 主循环；`LoadChartAsync` 用 generation 丢弃过期结果。

## 3. 数据流

### 3.1 K 线 → 图表

```text
LoadChartAsync(symbol, period)
  → MarketDataRepository.GetKlineAsync()
      → LocalMarketCache（命中且新鲜 → 返回，FromCache=true）
      → 否则 TqSdkRestClient /kline/{symbol}/{duration_ns}
  → KlineBarDto[] → ToBar() → Bar[]
  → BuildScene()（指标、pane 配置、颜色）
  → TqChartControl.SetScene()
  → Render() → ICustomDrawOperation.Render()
  → TqChartRenderer.Render(SKCanvas, scene, viewport, crosshair, theme)
```

- 只遍历 `VisibleRange`，不重绘 20k 根全量数据。
- EMA/BOLL 叠加在 `main` pane；成交量/RSI/MACD/ATR 是可按需增删的副图。
- `BuildPanes()` 的 pane 顺序 = 拖拽分隔条时 heights 的下标，改动时必须同步。
- 主图周期在 `MainWindow.Periods` 集中定义；Ctrl+滚轮通过
  `TqChartControl.PeriodStepRequested` 调 `StepPeriod()`。

### 3.2 Quote / 交易增量 → UI

```text
node WS /stream
  → MarketStreamClient（后台 read loop）
      ├── quotes → QuoteBook.Apply（字段级稀疏合并）
      └── trade topics → TradingDataDto → TradingBook.Apply
  → MainWindow.OnTick()（250ms，Dispatcher）
      ├── RefreshQuote/RefreshAccount/RefreshBlotters
      ├── ViewModel.ObservableCollection 行模型
      └── WorkspaceComponentFactory.RefreshCharts()（500ms，工作区组件）
```

- `QuoteBook` 不会把每一帧直接绑定到控件。
- 主交易页右侧依次为行情/分笔/盘口/三键下单，四段均可用 splitter 调整；
- 自研布局的模型/视图见 `board/docs/NATIVE_LAYOUT.md`；交易页右栏和自定义页面
  都已使用 `PanelLayoutView`；交易右栏持久化到 `trade-layout.json`，自定义页走
  `WorkspacePageStore` 的 `PageLayout` JSON；主页面外层也已迁移，布局写入
  `trade-page-layout.json`；顶部「新标签」可动态创建自定义页面，标签顺序与激活页持久化；
- `WorkspaceQuoteWidget` / `WorkspaceOrderBookWidget` / `WorkspaceTapeWidget` 与工作区共用；
  三键下单走 `PlaceTicketAsync` / `PlaceCloseAsync`，平仓自动选净持仓方向与今/昨仓；
- K 线拖到最左端由 `TqChartControl.HistoryRequested` 触发 `LoadOlderBarsAsync`，
  用 `before` 游标分页并把新 bar prepend 后平移 Viewport；
- `RefreshBlotters` 从 `TradingBook.Snapshot()` 生成不可变行记录；持仓行会叠加
  当前 `QuoteBook` 的最新价并重算浮动盈亏；
- `StreamSymbols` 自动包含自选、当前合约、持仓合约和期权页最近档位，
  变更后在下一 UI tick 增量更新 WS 订阅；
- `TradingTableView.SetRows` 按内容去重，保留滚动位置/选中行。

### 3.3 下单/撤单/反手/移仓

```text
WorkspaceOrderTicketWidget / MainWindow 按钮
  → WorkspaceContext.SubmitOrder 等回调
  → MainWindow.SubmitOrderRequestCoreAsync / CancelOrderCoreAsync / ...
  → TqSdkTradingClient REST
  → 重新 GET /account /positions /orders /trades?account=<当前账户>
  → TradingBook.Apply(snapshot)
  → 下一帧 RefreshBlotters
```

所有写操作入口都在 `MainWindow` 的 `*CoreAsync` 方法，工作区只依赖
`WorkspaceContext` 的回调；不要在组件里直接 new HTTP client。

## 4. 关键方法索引

| 位置 | 方法 | 作用 |
|---|---|---|
| `MainWindow.axaml.cs` | `LoadAsync` | 启动装配、连接 node、首屏加载 |
| `MainWindow.Chart.cs` | `LoadChartAsync` / `BuildScene` / `BuildPanes` / `ApplyIndicatorSettings` | 图表数据、指标参数、pane 配置 |
| `IndicatorSettings.cs` | `Normalized` / `Load` / `Save` | 指标参数与叠加/副图开关持久化 |
| `IndicatorConfigWindow.cs` | `ShowAsync` | 单个指标的参数与输出样式配置对话框 |
| `AlgoOrderWindow.cs` | `AlgoOrderDialog` / `AlgoOrdersWindow` | 冰山/增强冰山/TWAP 参数与任务列表/撤销 |
| `MainWindow.axaml.cs` | `SubmitAlgoCoreAsync` / `ListAlgosAsync` / `CancelAlgoCoreAsync` | 算法任务 REST 入口 |
| `MainWindow.MarketTabs.cs` | `RefreshContractList` / `RefreshContractQuotes` / `LoadOptionChainAsync` / `ApplyOptionTopWidthColumns` | 合约列表两级筛选、TradingTableView 列偏好、前 500 个合约行情订阅、期权链/收益腿/双 K 线、档位订阅与希腊值列开关 |
| `ContractBrowser.cs` | `Apply` / `Products` / `Exchanges` | 合约列表纯过滤：期货白名单、期权/组合/现货/指数与大商所月均合约隐藏、交易所→品种两级 |
| `AccountVault.cs` | `Upsert` / `GetSecret` / `Remove` | AES-256-GCM 凭据保险箱、0600 密钥/原子 JSON、编辑留空保留密文 |
| `GatewayConfigBuilder.cs` / `GatewaySupervisor.cs` | `Build` / `StartAsync` | 每账户独立 gateway TOML/随机回环端口/进程重启与清理 |
| `AccountWorkspace.cs` | `StartAsync` / `TestAsync` / `GetPortfolioAsync` | 保险箱 → gateway → node 动态账户注册、自动恢复、失败隔离 |
| `AccountManagerWindow.cs` / `AccountSummaryWindow.cs` | `SaveFormAsync` / `RefreshAsync` | 账户增删改启停、分组/标签、汇总权益、逐账户/净敞口 |
| `SettlementWindow.cs` / `TransferWindow.cs` | `QueryAsync` / `SubmitTransferAsync` | CTP 结算单归档/导出、银行/签约/余额/转账/流水、幂等与二次确认 |
| `RuntimeStatusWindow.cs` | `RefreshAsync` | Web Ops 对齐：readyz、网关进程指标、Tick/K 线缓存、账户截面、组合持仓，3 秒刷新 |
| `ScreenPlacementMath.cs` | `Clamp` | 多显示器工作区最大交集选择与高 DPI 像素尺寸换算 |
| `TqSdk.StrategyHost/Program.cs` | 独立策略进程：list/start/event/stop，只返回意图 |
| `TqSdk.StrategyHost.Client/StrategyHostClient.cs` | 策略 host IPC 客户端 |
| `TqSdk.Strategy.Contracts/StrategyContracts.cs` | StrategyEvent/Decision/Intent 和 IStrategyPlugin |
| `TqSdk.Strategies.BuiltIn/SmaCrossStrategy.cs` | 内置均线交叉示例策略 |
| `TqSdk.IndicatorHost/PluginTrustSettings.cs` | 清单哈希、未签名策略、哈希白名单和 ECDSA 公钥信任 |
| `TqSdk.Host.Contracts/PluginManifest.cs` | 插件完整性清单和签名载荷 |
| `OptionTermStructureWindow.cs` | 调用 `/option/surface` 绘制 ATM IV 期限结构 |
| `TqSdk.Contracts/MarketDataContracts.cs` | 期权曲面响应 DTO |
| `OptionsPageState.cs` | `Normalized` / `Load` / `Save` | 期权页尺寸、K 线周期、收益范围/IV/天数、三级选择与组合腿持久化；`schemaVersion=2` 自动宽度迁移 |
| `InitialLayouts.cs` | `MainTradePage` / `TradeRightPage` | 首页与自研右栏初始布局/权重单一来源 |
| `TqSdk.Ui/UiTokens.cs` | `Fonts` / `Sizes` / `Dark` / `Light` / `OptionsPage` | 字体、字号、尺寸、颜色、指标色、初始布局常量唯一来源 |
| `WorkspaceView.axaml(.cs)` | `LoadAsync` / `ApplyPageAsync` | 自定义页面、PageLayout 持久化 |
| `WorkspacePanelComponentFactory.cs` | `Create/Refresh` | 工作区组件适配自研布局 |
| `WorkspaceComponentFactory.Tables.cs` | `CreatePositionsTable` 等 | 工作区交易表列与行操作 |
| `OptionTQuoteControl.cs` | `SetChain` / `UpdateQuotes` | T 型期权报价自绘布局 |
| `MarketListModels.cs` | `ContractRow` / `OptionRow` | 合约/期权行格式化与实时更新 |
| `OrderTicketPlanner.cs` | `PlanClose` | 三键平仓的今/昨仓和手数规划 |
| `TqSdk.Layout/LayoutModel.cs` | `LayoutOperations.Split/Close` | 自研递归页面布局模型 |
| `TqSdk.Layout/PanelLayoutView.cs` | `BuildSplit/BuildPanel` | 递归 Grid、Splitter、浮动/关闭 |
| 同上 | `LoadChartAsync` | 拉 K 线、generation 防过期、数据源标记 |
| 同上 | `BuildScene` | 指标计算、pane/序列构造、主题色 |
| 同上 | `BuildPanes` | 当前启用副图的顺序与权重 |
| 同上 | `BuildPeriodStrip` / `SetPeriodIndex` / `StepPeriod` | 平铺周期条与 Ctrl+滚轮切周期 |
| `WatchlistView.cs` | `OnWheel` | 自选列表滚轮切合约 |
| 同上 | `ResizeChartPanes` | 副图高度拖拽 → pane 权重 |
| 同上 | `SubmitOrderRequestCoreAsync` 等 | 交易写操作唯一入口 |
| 同上 | `RefreshBlotters` | snapshot → 持仓/委托/成交行 |
| `TqChartControl.cs` | `OnPointerPressed/Moved/Released` | 平移、pane 分隔条拖拽 |
| 同上 | `OnPointerWheelChanged` | 普通缩放 / Ctrl+周期切换 |
| 同上 | `HitTestSeparator` | pane 分隔线命中（±4px） |
| `TqChartRenderer.cs` | `Render` / `DrawCandles` / `DrawSeries` / `DrawHoverBarInfo` | Skia 绘制；涨 K 空心；光标 K 线左上角 OHLCV 浮层 |
| `ChartHoverInfo.cs` | `Build` | 光标 K 线的时间/OHLC/涨跌/振幅/成交量格式化（中国时区） |
| `WorkspaceWindow.axaml.cs` | `ApplyPageAsync` / `SaveCurrentAsync` | PageLayout 加载/保存 |
| `AccountSelection.cs` | `Ids` / `Resolve` / `ShouldShowPicker` | 多账户回退规则（当前→默认→首个） |
| `MainWindow.axaml.cs` | `SwitchAccountAsync` / `UpdateAccountPicker` | 顶栏切换账户：重连 WS、清空交易簿、重载快照 |
| `WorkspaceComponentFactory.cs` | `CreateComponentContent` / `RefreshCharts` | 组件内容创建与定时刷新 |
| `WorkspacePageStore.cs` | `LoadAsync` / `SaveLayoutAsync` / `MovePageAsync` | index/pages 持久化（写盘串行化） |
| `WorkspaceTabReorder.cs` | `Resolve` | 自定义标签拖拽的索引计算（纯函数） |
| `TradingDay.cs` | `Of` / `LatestSessionBars` / `BuildVwap` | 夜盘交易日归组、分时初始范围与均价线重置 |
| `OptionTQuoteControl.cs` | `SetChain` / `CenterOnAtmIfNeeded` / `SetSelected` | T 型报价：CALL/PUT 两侧各有“买/卖”勾选列，平值行加粗并保持居中，行高 26 |
| `OptionPayoffControl.cs` | `SetData` / `ExpiryProfit` / `CurrentProfit` / `RefreshTheme` | 组合收益曲线：多空腿方向、到期实线/估值虚线、0 轴、盈亏平衡点、最大亏损线、逐腿手数 |
| `OptionComboOrderPlanner.cs` | `Build` | 组合一键报单规划：多头按卖一、空头按买一，缺价格/交易所时整组拒绝 |
| `MainWindow.MarketTabs.cs` | `PopulateOptionProductChoices` / `LoadOptionPanelChartAsync` | 三级选择器、双纯 K 线、共享周期 |
| `TradingTableView.cs` | `SetRows` / `ApplyView` / `MoveColumnBefore` / `CanReorderRows` / `RequestRowReorder` / `BuildCsv` / `CopyToClipboardAsync` | 排序、筛选、列宽/列顺序拖拽、可选行拖动排序、滚动/选中保持、TSV 复制/CSV 导出 |
| `TableRowReorder.cs` | `TableRowReorderMath.InsertIndex` / `TableRowReorderEventArgs` | 行拖拽落点计算（先移除源行再插入） |
| `TableExport.cs` | `BuildCsv` / `BuildTsv` | CSV/TSV 转义与行列拼接（纯函数，可单测） |
| `TableLayoutStore.cs` | `SetWidth/SetOrder/GetSort/Save` | 列宽/显隐/顺序原子持久化 |
| `MainWindow.Chart.cs` | `BuildScene` / `LatestSessionBars` / `BuildIntradayAverage` | 分时模式、单日初始视口、多日滚轮缩放 |
| `InstrumentSearchIndex.cs` | `BuildTokens` / `DeriveProductCode` | 产品代码 + 月份/指数/主连 token 化搜索 |
| `ChartScene.cs` | `IsIntraday` | 分时场景标记；主图跳过蜡烛 |
| `WatchlistView.cs` | `AddTab` / `SelectTab` / `AddQueryAsync` / `SearchSuggestionsAsync` / `MoveWatchItem` | 多标签自选、模糊补全、列偏好、滚轮切换、合约行拖动排序 |
| `WatchlistManager.cs` | `AddTab/RemoveTab/RenameTab/UpdateAll` | 全终端共享自选数据与持久化 |
| `MainWindow.axaml.cs` | `SearchSymbols` / `AddWorkspaceTab` | 自选模糊搜索回调、动态顶层页恢复 |
| `PanelLayoutView.cs` | `FloatPanel/ClosePanel/ClearPanel/TryDockFloatingCard` | MDI 浮动卡片、空 panel 停靠、关闭/清空 |
| `AppLog.cs` | `Write` / `Flush` | 有界队列异步日志，调用线程不做磁盘 I/O |
| `AppTheme.cs` | `Initialize` / `SetLight` | 颜色资源、Fluent 与图表/表格配色同步切换 |

## 5. 日志

`AppLog` 使用**有界队列 + 单后台写线程**：业务线程只格式化并入队，
stderr/文件 I/O 全部移到 `tqsdk-log-writer` 线程；队列满时丢弃并记录计数，
不会阻塞行情/渲染/交易线程。输出：

```text
~/.local/share/tqsdk/board/logs/desktop-YYYYMMDD.log
```

环境变量：

| 变量 | 作用 |
|---|---|
| `TQSDK_LOG_LEVEL=trace/debug/info/warn/error` | 日志级别，默认 info |
| `TQSDK_LOG_FILE=/path/desktop.log` | 覆盖日志文件 |
| `TQSDK_LOG_CONSOLE=0` | 不写 stderr |
| `TQSDK_LOG_QUEUE=8192` | 队列容量（128..1,000,000） |

已覆盖的关键位置（category）：

- `Connect`：node URL、客户端初始化、启动失败；
- `Catalog`：合约数量、是否来自 API；
- `Chart`：K 线 symbol/period/bar 数/缓存/耗时、周期切换、加载失败；
- `MarketStream`：状态迁移、订阅数；
- `Trading`：快照 count、下单/撤单/全撤/反手/移仓结果与错误；
- `Workspace`：页面创建/激活/保存/布局损坏；
- `Theme`：深浅切换；
- `Process`：未处理异常/Task 异常。

**不要**在每 tick/每帧里打日志；否则会破坏 UI 帧预算。排查交易问题优先 grep：

```bash
rg '\[Trading\]|\[Chart\]|\[MarketStream\]' \
  ~/.local/share/tqsdk/board/logs/desktop-$(date +%Y%m%d).log
```

## 6. 常见排查

### 图表显示“离线”，没有 K 线

- `DataSourceText` 为“离线”表示没有成功拿到 bar；
- `no-data` 表示该合约/周期暂时没有 K 线，客户端会做两次 300ms 重试；
- 历史分页可用 `TQSDK_SELFTEST_HISTORY=1` 在启动后自动请求一页验证；
- 看 `StatusText` 的“图表加载失败/连接失败”；
- 看 `[Chart]` / `[Connect]` 日志；
- 确认 `TQSDK_NODE_URL` 指向的 node 有 `/healthz`、`/kline/...` 数据；
- 不再有“看起来像行情”的随机兜底，空图就是真的没数据。

### 有账户但没有行情/涨跌

- 行情依赖 WS `/stream`；看 `[MarketStream]` 是否 Online、订阅数；
- 周六/收盘时`last_price` 可能为 null，但 K 线仍可来自缓存，`DataSourceText` 会显示“缓存”。

### 下单失败

- 看 `[Trading] insert ... ok=False msg=...`；
- 常见原因：node 的交易网关未连接、合约不存在、保证金/可平不足、目标合约无行情（移仓）；
- 工作区与主窗口走同一个 `*CoreAsync` 入口，日志一致。

### 布局损坏

- `[Workspace] page ... layout corrupt` 会回退默认布局；
- 布局文件：`TQSDK_WORKSPACE_PATH/index.json`、`pages/<id>.layout.json`；
- 修改组件标识后如果旧布局不兼容，删除对应 layout 文件即可重建设计。

## 7. 扩展指南

### 新增周期

只改 `MainWindow.Periods`（`(Label, DurationNs)` 数组）；周期条会自动生成。
若 node 的 K 线缓存不支持该周期，需在 node 侧确认 duration 支持。

### 新增主图叠加指标

1. 在 `AppTheme` 增加 ChartColor；
2. 在 `BuildScene` 计算数组并 `series.Add(... PaneId="main")`；
3. 在 `BuildPaneMenu` 增加 CheckBox；
4. 在 `MainPaneTitle` 中加入名称（可选）。

### 新增副图

1. 在 `_enabledPanes`/`BuildPanes` 增加 pane id/标题/权重；
2. 在 `BuildScene` 用 F# 指标计算，并指定 `PaneId`；
3. 在 `BuildPaneMenu` 增加开关；
4. 保持 `BuildPanes()` 顺序与 `TqChartControl` 发出的 heights 顺序一致。

### 新增工作区组件

1. `WorkspaceComponentFactory.CreateComponentContent` 识别 id；
2. 实现 widget（只依赖 `WorkspaceContext`）；
3. 加入 `AddWidget` 的菜单/计数；
4. `RefreshCharts` 中调用 widget.Update；
5. 默认布局加入 `CreateLayout`。

### 新增交易表

1. 定义 `TableColumn<T>`（Key/Header/Width/Value/Format/Foreground/CellFactory）；
2. 使用 `TradingTableView<T>(tableId, columns, AppTheme.TableLayouts?, rowKey, AppTheme.TableTheme)`；
3. 行数据来自 ViewModel/snapshot，不要在 cell 里发 HTTP；
4. 通过 `SetRows` 更新，避免直接操作 TableView.ItemsSource。

### 新增顶层标签页

主窗口已有 `MainTabs`（`交易 / 合约列表 / 期权` + 动态自定义页）：

- `Ctrl+1..4` 切换；Tab 头也可点击；
- 合约列表为两级标签：`全部合约 / 主连 / 指数 / 各交易所`；选中交易所后再出现品种页；
- 合约列表只展示期货、主连、指数，期权（含 `FUTURE_OPTION`）、组合、现货、标的指数全部隐藏；
  大商所月均合约（如 `DCE.l2701F`，名称为“月均聚乙烯”）也在 `ContractBrowser` 统一过滤；
- 双击合约打开图表并同步下单板；
- 期权页调用 `/catalog/options/products`、`/catalog/option-chain/{underlying}` 和
  `/option/analytics/{underlying}`；T 型报价由 `OptionTQuoteControl` 自绘（CALL 左/PUT 右/行权价居中），
  只展示最近到期、距标的最近的 60 档行权价，并把这些合约加入 WS 订阅；
- T 型报价每一侧都有独立的“买/卖”两列，可同时构造多空腿；复选框列宽 32px，
  数据字号 13、表头 12.5、行权价 14，平值行整行加粗；
- 收益曲线面板右上角“一键买入/一键建仓”按每条腿方向以对价报开仓单，
  先整体规划，任一腿缺少交易所或盘口价格时不下任何单，结果按实际成功腿数汇总；
- 新增静态页：在 `MainWindow.axaml` 增加 TabItem + 控件，数据访问走现有 REST 仓库；
- 自定义页面通过顶部“新页面”创建为顶层 TabItem（`WorkspaceView`，隐藏内部工具栏）；
- 启动时读取 `workspaces/index.json` 恢复所有顶层自定义页；页面布局按 `page.Id` 保存。

## 8. 当前未完成 / 已知问题

- 顶层自定义页支持右键删除/上移/下移和拖拽重排，静态三标签固定；主页面动态组件添加入口已接通；
- 合约列表使用 `TradingTableView` 持久化列宽/显隐/顺序，并对当前筛选结果前 500 个合约
  订阅行情；期权页按 10/20/30/60/120 档位控制加载与订阅范围，希腊值列可隐藏并持久化；
- 多账户、结算单、银期转账代码与 fail-closed 测试已完成；真实 CTP 柜台验收需可用
  SimNow 前置/银行权限（见 `docs/MULTI_ACCOUNT_CLIENT.md`）；
- 交易表导出未实现；10k 行 Release 复测未做；
- 浮动卡片跨页面/跨显示器停靠、长稳 2h/内存曲线未做；
- 分时图当前按自然日聚合；夜盘跨日会拆成两个交易日，后续可按交易所交易日历聚合；
- `TqSdk.Table` 的主题 fallback 只用于独立库测试，客户端实际配色来自 `AppTheme`。

## 8.1 近期新增模块

| 文件 | 说明 |
|---|---|
| `MarketColumnStore.cs` | 盘口/分笔列宽 JSON 持久化，AOT-safe source-gen |
| `DesktopJsonContext.cs` | 窗口/页面/自选/主题/期权页状态 source-generated JSON metadata |
| `WindowPlacementStore.cs` | 主窗口几何/最大化状态恢复 |
| `TqSdk.Ui/UiTokens.cs` | 设计 token：字体、字号、控件/表格尺寸、明暗配色、指标色、期权页默认值 |
| `TqSdk.Desktop/InitialLayouts.cs` | 首页/右栏默认布局，只引用 `UiTokens.Layout` 与比例常量 |
| `TqSdk.Desktop/OptionsPageState.cs` | 期权页布局、选择项与组合腿持久化（原子写、损坏回退默认） |
| `TqSdk.Desktop/OptionComboOrderPlanner.cs` | 期权组合腿 → BEST 开仓报单的纯规划与整体校验 |
| `TqSdk.Chart.Core/ChartHoverInfo.cs` | 图表十字光标 OHLCV 摘要，AOT 安全、可单测 |
| `TqSdk.IndicatorHost/TipServer.cs` | TIP1 hello/list/compute 服务、插件计算和错误协议 |
| `TqSdk.IndicatorHost/PluginCatalog.cs` | 内置/用户 F# DLL 发现、ALC 加载、descriptor 校验 |
| `TqSdk.IndicatorHost.Client/IndicatorHostProcess.cs` | host 路径解析、启动、READY、清理 |
| `TqSdk.IndicatorHost.Client/IndicatorCompilerProcess.cs` | 启动 FCS 编译工具并解析安装结果 |
| `TqSdk.Host.Contracts/TipTransport.cs` | UDS 与命名管道统一 Stream 传输 |
| `TqSdk.Host.Contracts/TipProtocol.cs` | TIP1 帧、TipHeader/TipCodec、指标二进制 payload |
| `TqSdk.Host.Contracts/IndicatorHostContracts.cs` | 编译诊断/安装结果 DTO（客户端专用） |
| `TqSdk.Desktop/MainWindow.Indicators.cs` | 异步指标缓存、源码导入、插件面板/曲线映射 |
| `TqSdk.Chart.Core/ChartDrawings.cs` | 水平线/趋势线/斐波那契/文字绘图模型 |
| `TqSdk.Chart.Avalonia/TqChartControl.cs` | 绘图工具/价格轴输入、命中测试和 `DrawingCreated` 事件 |
| `TqSdk.Desktop/ChartDrawingStore.cs` | 按 symbol+period 持久化图表绘图（`TQSDK_CHART_DRAWINGS`） |
| `TqSdk.Layout/PanelLayoutView.cs` | 浮动卡片持久化、跨页面移动事件与恢复 |
| `TqSdk.Desktop/WorkspaceView.axaml.cs` | 浮动组件移动到其他页面并写入目标页布局 |
| `TqSdk.Desktop/IndicatorConfigWindow.cs` | 单指标参数、输出样式（线型/粗细/颜色）和卸载 |
| `TqSdk.Desktop/PluginIndicatorSettings.cs` | 插件/内置指标参数与输出配置规范化、原子持久化 |
| `samples/indicators/IndicatorTemplate.fs` | 可直接导入的通用第三方指标模板 |
| `samples/indicators/MultiEma.fs` | 可直接导入的 6 EMA 第三方指标示例 |
| `samples/indicators/README.md` | 第三方指标源码/参数/输出/导入与排错说明 |
| `samples/indicators-csharp/TqSdk.Indicator.CSharp.Template.slnx` | C# 指标模板解决方案（插件 + contracts） |
| `samples/indicators-csharp/CSharpEmaPlugin.cs` | C# 预编译指标 DLL 示例（双 EMA） |
| `samples/indicators-csharp/README.md` | C# 指标构建、清单生成与安装说明 |
| `samples/strategies-csharp/TqSdk.Strategy.CSharp.Template.slnx` | C# 策略模板解决方案（插件 + contracts） |
| `samples/strategies-csharp/SmaCrossTemplateStrategy.cs` | C# 策略模板 + SMA 交叉示例 |
| `samples/strategies-csharp/README.md` | C# 策略构建、安装与安全边界 |
| `samples/strategies-fsharp/TqSdk.Strategy.FSharp.Template.slnx` | F# 策略模板解决方案（插件 + contracts） |
| `samples/strategies-fsharp/SmaCrossTemplateStrategy.fs` | F# 策略模板 + SMA 交叉示例 |
| `samples/strategies-fsharp/README.md` | F# 策略构建、安装与安全边界 |
| `scripts/package_plugin_templates.sh` | 生成四个独立可编译的插件模板 zip（release assets） |
| `../docs/STRATEGY_PLUGINS.md` | 策略插件 v1 契约、事件/意图、安装与限制 |
| `../docs/ADR-0002-PLUGIN-CONTRACTS.md` | 指标/策略契约 v1、语言策略、信任边界 |
| `scripts/publish_native_aot.sh` | NativeAOT 客户端 + 自包含 IndicatorHost/Compiler 发布入口 |

## 9. 环境变量速查

| 变量 | 说明 |
|---|---|
| `TQSDK_NODE_URL` | node REST/WS 地址，默认 `http://127.0.0.1:18081` |
| `TQSDK_NODE_TOKEN` | 可选 Bearer token |
| `TQSDK_CACHE_PATH` | 本地 K 线/目录缓存 SQLite |
| `TQSDK_WORKSPACE_PATH` | 页面布局根目录 |
| `TQSDK_WINDOW_PLACEMENT` | 窗口几何 JSON 路径，默认 `~/.local/share/tqsdk/board/window.json` |
| `TQSDK_MARKET_COLUMNS_PATH` | 盘口/分笔列宽文件，默认 `~/.local/share/tqsdk/board/market-columns.json` |
| `TqSdkAot=true` | 发布时启用 NativeAOT（由 `scripts/publish_native_aot.sh` 设置） |
| `TQSDK_OPEN_WORKSPACE=1` | 启动后打开工作区 |
| `TQSDK_THEME=light\|dark` | 覆盖启动主题 |
| `TQSDK_FRAME_LOG=1` | 输出 UI 帧 p50/p95/p99 |
| `TQSDK_LOG_LEVEL` | 日志级别 |
| `TQSDK_LOG_FILE` / `TQSDK_LOG_CONSOLE` / `TQSDK_LOG_QUEUE` | 异步日志输出目标/队列容量 |
| `TQSDK_INDICATOR_SETTINGS` | 指标参数 JSON 路径 |
| `TQSDK_INDICATOR_HOST` | 覆盖 IndicatorHost 可执行文件路径（测试/部署） |
| `TQSDK_INDICATOR_COMPILER` | 覆盖 FCS 编译工具路径 |
| `TQSDK_INDICATOR_PLUGINS` | 用户指标插件目录，默认 `~/.local/share/tqsdk/plugins/indicators` |
| `TQSDK_PLUGIN_SETTINGS` | 用户插件开关/参数 JSON 路径，默认 `~/.local/share/tqsdk/board/plugin-indicators.json` |
| `TQSDK_SELFTEST_INDICATOR_HOST=1` | 启动后验证 host/EMA/ChartScene，写 `indicator-host` 自检 |
| `TQSDK_SELFTEST_INDICATOR_IMPORT=1` | 启动后编译导入示例 `.fs` 并验证插件曲线 |
| `TQSDK_OPTIONS_PAGE_PATH` | 期权页状态 JSON 路径，默认 `~/.local/share/tqsdk/board/options-page.json` |
| `TQSDK_WATCHLIST_PATH` | 自选多标签 JSON 路径 |
| `TQSDK_TABLE_LAYOUT_PATH` | 自选列宽/顺序 JSON 路径 |
| `TQSDK_ACCOUNT_VAULT_PATH` / `TQSDK_ACCOUNT_KEY_PATH` | 账户保险箱/密钥路径 |
| `TQSDK_ACCOUNT_STATE_DIR` / `TQSDK_GW_BIN` | 动态 gateway 状态目录/可执行文件 |
| `TQSDK_SETTLEMENT_ARCHIVE_DIR` | 结算单本地归档目录 |
| `TQSDK_TRANSFER_MAX_AMOUNT` / `TQSDK_TRANSFER_DAILY_LIMIT` | 转账单笔/日累计限额（0=不限制） |
| `TQSDK_TRADE_PAGE_LAYOUT` / `TQSDK_TRADE_RIGHT_LAYOUT` | 主页面/右栏布局覆盖路径（隔离测试用） |
| `TQSDK_SELFTEST_ACCOUNT_SWITCH=beta,alpha` | 启动后依次切换账户，结果写 `TQSDK_SELFTEST_OUTPUT` |
| `TQSDK_SELFTEST_TABLE_EXPORT=watchlist\|orders\|positions\|trades` | 复制表格并导出 CSV，结果/CSV 写 `TQSDK_SELFTEST_OUTPUT` 同目录 |
| `TQSDK_SELFTEST_TAB_DRAG=1` | 自定义标签重排 + 持久化自检 |
| `TQSDK_SELFTEST_INDICATOR_SETTINGS=1` | 应用非默认指标参数并校验 series/pane/持久化 |
| `TQSDK_SELFTEST_ALGO=1` | 创建冰山任务→列表→撤销的 node 集成自检 |
| `TQSDK_SELFTEST_OPTIONS_PAGE=1` | 期权链/买腿+卖腿/一键建仓按钮/双 K 线/平值居中自检 |
| `TQSDK_SELFTEST_OPTION_THEME=1` | 明暗主题切换后期权/标的 K 线背景色自检 |
| `TQSDK_SELFTEST_OPTIONS_STATE=save\|verify` | 期权页尺寸/周期/范围/选择项/组合腿保存与重启恢复自检 |
| `TQSDK_SELFTEST_CONTRACT_BROWSER=1` | 合约列表期货白名单、两级标签、大商所月均合约隐藏自检 |
| `TQSDK_SELFTEST_GLOBAL_SEARCH=1` | 全局输入直达搜索→切图表/下单板，判定是否加入自选 |
| `TQSDK_TAB_DEBUG=1` | 输出标签拖拽命中/插入下标日志 |
| `TQSDK_SELFTEST_LAYOUT=<path>` | 工作区启动后序列化布局用于验收 |
| `TQSDK_SELFTEST_EMPTY_PANEL=1` | 清空 panel→选中→顶部组件填充自检 |
| `TQSDK_SELFTEST_PANEL_CLOSE=1` | 切分后关闭 panel 自检 |
| `TQSDK_SELFTEST_FLOAT_WATCHLIST_DOCK=1` | 浮动自选卡片→拖到空 panel 停靠自检 |
| `TQSDK_SELFTEST_WATCHLIST=1` | 多标签/列顺序自检，结果写 `TQSDK_SELFTEST_OUTPUT` |
| `TQSDK_SELFTEST_WATCHLIST_REORDER=1` | 自选合约行重排 + `watchlist.json` 顺序持久化自检 |
| `TQSDK_SELFTEST_WATCHLIST_RESTORE=1` | 重启后标签/列顺序恢复自检 |
| `TQSDK_SELFTEST_WATCHLIST_FUZZY=1` | 自选中文/拼音模糊搜索并加入合约自检 |
| `TQSDK_SELFTEST_INTRADAY=1` | 分时图加载/单日视口自检 |
| `TQSDK_SELFTEST_INTRADAY_ZOOM=1` | 分时滚轮缩小后可见多日自检 |
| `TQSDK_SELFTEST_TRADE_COLLAPSE=1` | 空格折叠整个交易面板子树自检 |
| `TQSDK_SELFTEST_NEW_PAGE=1` / `TQSDK_SELFTEST_WORKSPACE_TABS=1` | 动态自定义页创建/重启恢复自检 |
| `TQSDK_BLOTTER=orders\|trades` | 工作区启动默认交易页签（验收截图用） |


## 策略工作台与插件信任（A1/A2）

| 文件 | 作用 |
| --- | --- |
| `src/TqSdk.Strategy.Trading/ShadowStrategyAccount.cs` | 影子成交/盈亏/权益/回撤；`StrategySession` 意图/日志与可配置 K 线容量（实盘 800，回测完整区间） |
| `src/TqSdk.Desktop/StrategyController.cs` | StrategyHost 生命周期、descriptor、bar 预热/轮询、回测逐根回放、事件串行化 |
| `src/TqSdk.Desktop/StrategyWorkbenchState.cs` | 策略页选择/参数/周期共享状态 |
| `src/TqSdk.Desktop/StrategyWorkbenchWidgets.cs` | 策略列表、回测合约选择（含 KQ.m/KQ.i）、监控（日志/意图/成交/权益） |
| `src/TqSdk.Desktop/StrategyChartWidget.cs` | 策略 K 线 + 策略声明指标线（主图/副图/图例）+ 影子成交买卖点 |
| `src/TqSdk.Desktop/StrategyChartWindow.cs` | 回测运行中取最近 600 根、结束后保留完整区间；成交时间到 bar 下标的二分定位 |
| `src/TqSdk.Desktop/PluginManagerService.cs` | 指标/策略目录扫描、信任 allowlist、清单生成、卸载 |
| `src/TqSdk.Desktop/PluginManagerWindow.cs` | 统一插件管理 UI |
| `src/TqSdk.Desktop/CacheManagerWindow.cs` | 本地行情缓存规模查看/清理窗口（图表菜单） |
| `src/TqSdk.Desktop/MainWindow.TradingStatus.cs` | 顶栏交易日/交易阶段轮询与交易日历 tooltip |
| `src/TqSdk.Host.Contracts/PluginTrustPolicy.cs` | 指标/策略共享清单/哈希/签名信任策略 |
| `tests/.../FuzzTests.cs` | TIP1/二进制/清单/信任/compiler 输入确定性 fuzz |
| `tests/.../StrategyFuzzTests.cs` | 策略 IPC JSON/descriptor/影子账户 fuzz |

自检环境变量：`TQSDK_SELFTEST_STRATEGY=1`（host→预热→影子成交→输出 JSON）、
`TQSDK_SELFTEST_STRATEGY_BACKTEST=1`（按区间回测，结束后面板逐页签统计
真实 `TableViewRow`/`ListBoxItem` 数量并写入 `monitorTabs`，捕获 AOT 隐藏页签回归；
配合 `TQSDK_SELFTEST_BACKTEST_REPEAT=1` 连跑两次并校验第二次汇总自动切换；
`TQSDK_SELFTEST_BACKTEST_EDGE=stop|empty|limit` 覆盖中途停止、空区间和触顶提示）、
`TQSDK_SELFTEST_PLUGIN_MANAGER=1`（扫描目录/信任状态）、
`TQSDK_OPEN_STRATEGY_PAGE=1`（启动即切到策略页）。
