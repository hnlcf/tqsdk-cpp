# TQSDK Native Board（Avalonia 实验线）

> 状态：**原生终端垂直切片已跑通（图表 + 搜索 + 持仓/委托/成交 + 下单板），仍不是生产前端**。
> 当前 Web/Tauri Board 继续作为稳定参考实现；本目录只做原生重写验证。
>
> 决策记录：[../../docs/ADR-0001-NATIVE-AVALONIA.md](../../docs/ADR-0001-NATIVE-AVALONIA.md)
> 代码地图/日志/排查：[../docs/NATIVE_CODE_MAP.md](../docs/NATIVE_CODE_MAP.md)
> 自研页面布局抽象：[../docs/NATIVE_LAYOUT.md](../docs/NATIVE_LAYOUT.md)
> PoC 计划与通过标准：[../docs/NATIVE_POC.md](../docs/NATIVE_POC.md)
> 插件系统设计提案：[../docs/NATIVE_PLUGINS.md](../docs/NATIVE_PLUGINS.md)

## 1. 当前能做什么

- 纯原生 Avalonia 窗口，不使用 WebView，不加载 Web 前端。
- 从 node REST `/kline/{symbol}/{duration_ns}` 拉取真实 K 线。
- 从 node WebSocket `/stream` 订阅行情；逐字段合并 quote diff，UI 定时采样，
  不把每个 tick 直接绑定到控件。
- SkiaSharp 直接绘制：K 线、成交量、右侧价格轴、底部时间轴、可增删的 pane、
  十字光标、鼠标滚轮缩放、左键拖动平移；光标所在 K 线在左上角显示
  时间/OHLC/涨跌/振幅/成交量浮层。
- 实时用最新价更新最后一根 K 线，并展示涨跌幅、WS 状态和渲染耗时。
- 对齐现有 Web Board 的四区布局：左侧自选、中间图表、右侧下单板、底部持仓/委托/成交；
- 顶层标签页：交易 / 合约列表 / 期权 + 动态自定义页；`新页面` 创建并持久化，`Ctrl+1..4` 切换；
- 合约列表：两层筛选（全部合约/主连/指数/交易所 → 品种），只展示期货；
  期权、组合、现货、标的指数和大商所月均合约（`DCE.*F`）自动隐藏；
- 期权页为原生 T 型报价：CALL 左、行权价中、PUT 右，显示最新/涨跌/IV/成交量/持仓/Delta；
  CALL/PUT 两侧各有“买/卖”勾选列，可同时构造多空腿；复选框列加宽到 32px，
  行内字号调大一档，平值行整行加粗并保持居中；
  下方收益曲线支持到期/估值、盈亏平衡点、最大亏损线、逐腿手数；
  右侧“一键买入/一键建仓”可按组合方向以对价报开仓单；面板尺寸/周期/范围/IV/天数、三级选择与已勾选组合（方向/手数）重启恢复；
  payoff 面板默认宽度为 T 型报价的 1/3，随窗口缩放自动重算；手动拖动后保存固定宽度，
  并保留 T 型报价至少 840px 的可读宽度，避免 18 个数据列被挤成省略号；
- 平铺周期条：1m/3m/5m/10m/15m/30m/1h/2h/4h/1d/1w；
- EMA/BOLL 叠加主图；成交量/RSI/MACD/ATR 可增删副图，拖动分隔线调整高度；
- `Ctrl+滚轮` 在图表上切周期，自选列表滚轮切合约；
- 自选/持仓/期权报价按 WS 实时刷新，持仓浮动盈亏按最新价重算；
- 交易页整体由自研 `PanelLayoutView` 托管：自选 / 图表 / 右侧四段 / 交易面板；
  组件无标题栏，仅深红色细线分隔；悬停右上角 `×` 关闭，右键切分/浮动/清空/关闭；
- 浮动组件为窗口内 MDI 卡片（标题条可拖动、右上角关闭），拖到空白 panel 松开即填充；
- 自选组件支持多标签：新增/删除/重命名，每个标签独立合约、列顺序和列宽；
  添加合约使用 AutoCompleteBox 模糊搜索（代码/中文/拼音/简称），选中即添加；
  表头可拖动换列、拖分隔线调宽，合约行可上下拖动调整顺序，偏好与顺序持久化；
- 下单板为「买开 / 卖开 / 平仓」三键，支持限价/对价/市价，默认对价；
- 交易面板（持仓/委托/成交 + 下单板）可整体空格收起/展开，也可拖动高度/浮动；
- 算法下单：下单板「算法」按钮支持冰山/增强冰山/TWAP，配置显示量、档位、时长、
  间隔、偏移与最大子单数；「组件 → 算法任务」查看进度并撤销任务；
- K 线向下拖动到最左端自动请求更早历史，并保持当前视口不跳动；
- K 线默认 1d，右侧保留 6 根空白；周期含 1m..4h/1d/3d/1w；“分时”模式含价格/均价线、默认只显示最新交易日，滚轮缩小可展开多日；
  夜盘按交易日归组（20:00 后及次日凌晨归下一交易日，周末顺延），均价线跨夜盘/日盘连续、换交易日重置；
  主图最新价水平线为浅灰虚线，主图/副图指标值在右侧显示同色 tag；
- 指标菜单可编辑 EMA/BOLL/RSI/MACD/ATR 参数，叠加与副图开关、参数一起
  持久化到 `~/.local/share/tqsdk/board/indicators.json`（可用 `TQSDK_INDICATOR_SETTINGS` 覆盖）；
- 顶层自定义页内置自研 `PanelLayoutView` 工作区：新页面、页面重命名、组件添加、递归切分/拖拽/浮动、布局按页保存/恢复；
- 顶栏「新标签」可直接创建新的顶层自定义页面标签；
- 工作区组件：五档盘口、行情信息、分笔、自选实时涨跌、三键下单、限价/对价/市价/五档价、FAK/FOK、预检、全撤、平当前、反手、移仓；
- 「组件 → 运行状态」对齐 Web Ops 页：readyz、网关进程指标、Tick/K 线缓存、
  账户截面和跨账户组合持仓，每 3 秒刷新；`TQSDK_OPEN_RUNTIME_STATUS=1` 可启动即打开；
- 期权页三级选择：交易所 → 品种 → 合约（underlying）；上下分栏：上栏左侧 T 型报价
  （CALL/PUT 内侧独立「选」列复选框）、右侧收益曲线（波动范围/IV/剩余天数可调，
  含横纵坐标、现价线、盈亏平衡点与鼠标十字线读数）；下栏左期权 / 右标的纯 K 线
  + 成交量，共用周期选择（1m/5m/15m/30m/1h/1d）；
- 合约搜索接本地 SQLite catalog，支持代码/中文/拼音/别名/typo；产品名、月份和指数/主连类型会拆成可组合 token，例如 `mazs`、`mazl`、`jczs`；
- 移仓目标合约从同品种未到期合约下拉选择，不再手填；
- 已接账户、持仓、委托、成交、下单、撤单（sim node 验证）；
- 多账户：自动读取 `/accounts`；顶栏账户下拉切换，切换时重连 `/stream?account=<id>`、
  清空旧交易簿并重载新账户快照，行情 `QuoteBook` 跨账户复用；仅一个账户时隐藏下拉；
  账户管理器支持 CTP/TQ 新增/编辑/停用/删除/分组、凭据 AES-GCM 保险箱、
  每账户独立 gateway 启动/重启、启动时自动恢复；账户汇总窗口提供逐账户/净敞口；
- 结算单/银期转账：CTP 结算单查询/确认状态/确认/本地归档/PDF 导出；银行、签约账户、
  银行资金、转入/转出/流水，转账需显式开启、二次确认、幂等键和单笔/日累计限额；
  账户汇总支持按 vault 分组过滤账户表、持仓与净敞口；
- 合约列表/期权表：合约列表列宽/显隐/顺序持久化、当前筛选前 500 个合约行情订阅；
  期权链支持 10/20/30/60/120 档位；T 型报价列顺序/显隐/紧凑行高可从「列设置」
  调整并持久化，希腊值开关迁移到列显隐模型；
- 窗口拖动缩放时暂停高频 UI 更新并做 150ms debounce，避免 resize 期间布局/绘制抖动；
- 主窗口启动位置/大小保存到 `~/.local/share/tqsdk/board/window.json`，可用 `TQSDK_WINDOW_PLACEMENT` 指向其它文件；
  启动时恢复、显示后二次校正、关闭时保存最后正常几何；多显示器/拔屏后自动 clamp；
- 所有交易表/自选表工具条支持「复制」（TSV，可直接粘贴 Excel）与「导出」（UTF-8 BOM CSV）；
  `Ctrl+C` 复制选中行；纯 UI 操作列（撤单/平仓等按钮）不进入导出；
- 分笔每行 18px 紧凑显示，盘口/分笔数据列居中，表头分隔条可拖拽调列宽；列宽保存到 `market-columns.json`；
- 自定义顶层页支持右键删除、上移/下移排序，也可直接拖拽标签重排（静态交易/合约/期权不参与）；
  顺序持久化到 `index.json`；`Ctrl+W` 关闭当前选中的 panel；
- 搜索输入 90ms debounce，catalog 初始化和模糊检索移出 UI 线程；
- 紧凑深/浅双主题：顶栏按钮或 `Ctrl+T` 实时切换，偏好持久化到 `~/.local/share/tqsdk/board/ui.json`；
- 关键路径日志：`AppLog` 使用有界队列异步写 `~/.local/share/tqsdk/board/logs/desktop-YYYYMMDD.log`；
  调用线程不等待磁盘/终端 I/O，队列满会丢弃并记录计数；
- 所有 UI/图表/表格颜色集中在 `AppTheme`（UI + 客户端图表调色板）与 `TableTheme` 注入点管理，桌面源码禁止散落色值（有单测守门）；
- K 线上涨为空心红 K，下跌及成交量在暗色主题使用 `#00F1F1`，亮色主题使用可读的 `#009E9E`；
- 12px 主字号、29px 表格行、27px 表头、TQ 金色品牌色、虚线十字光标；
- node 不可达时明确显示“离线/加载失败”，**不再生成合成 K 线**；图表数据源角标为 实时/缓存/离线。

本切片验证的结论：

1. Avalonia 12.2.0 + `ICustomDrawOperation` + SkiaSharp 可以在 Fedora/Wayland
   上直接启动并绘制。
2. 自绘 K 线不需要每帧经过高层 `DrawingContext`；只绘制可见 bar。
3. 4 pane、2,000 根可见 K 线的渲染耗时在调试构建下低于 16ms 预算，
   留有继续做指标、叠加层和交互的空间。
4. REST/WS 数据模型可以先独立于 UI 演进，后续可直接接到持仓/委托/成交表格。

## 2. 解决方案结构

```text
board/native/
├── TqSdk.Board.Native.slnx
├── Directory.Build.props        # nullable、warnings-as-errors、确定性构建
├── global.json                  # .NET 10 feature band
├── src/
│   ├── TqSdk.Contracts/         # REST/WS DTO + System.Text.Json source gen
│   ├── TqSdk.MarketData.Client/ # REST、WS、QuoteBook、重连/心跳、diff 合并
│   ├── TqSdk.Trading.Client/    # 交易 DTO/REST、TradingBook
│   ├── TqSdk.Cache/             # 客户端 SQLite 缓存（K线、目录、meta）
│   ├── TqSdk.Catalog/           # 28k 合约目录 + 拼音/模糊搜索索引
│   ├── TqSdk.MarketData/        # read-through K线/目录 repository
│   ├── TqSdk.Indicators/        # 独立 F# 指标数学库（无 UI/Core 依赖）
│   ├── TqSdk.Host.Contracts/      # TIP1 帧、UDS/命名管道、清单、信任策略
│   ├── TqSdk.Indicator.Contracts/ # 指标插件接口/DTO（零项目依赖）
│   ├── TqSdk.Strategy.Contracts/  # 策略插件接口/DTO（零项目依赖）
│   ├── TqSdk.Strategy.Trading/    # 策略影子账户/权益/意图记账
│   ├── TqSdk.Indicators.BuiltIn/  # 内置指标 F# 插件（走同一插件契约）
│   ├── TqSdk.IndicatorHost/      # 独立 .NET 指标 host（插件加载/计算/TIP1 server）
│   ├── TqSdk.IndicatorHost.Client/ # Desktop 侧 host 进程管理、IPC、导入编译进程
│   ├── TqSdk.Indicator.Compiler/ # FSharp.Compiler.Service 源码编译与缓存
│   ├── TqSdk.Supervisor/        # C# node/gw supervisor
│   ├── TqSdk.Chart.Core/        # 无 Avalonia/Skia 依赖的纯图表模型与数学
│   ├── TqSdk.Chart.Skia/        # 只负责 SkiaSharp 绘制
│   ├── TqSdk.Chart.Avalonia/    # TqChartControl，输入/视口/自定义 draw op
│   ├── TqSdk.Layout/            # 自研递归 Split/Panel 页面布局模型与视图
│   ├── TqSdk.Table/             # TableView 封装：排序/列宽/显隐/排序持久化、行操作、筛选
│   └── TqSdk.Desktop/           # Avalonia 桌面壳、工作区、主题、交易页面
├── ../../sql/                 # C++/C# 共享 SQL 源（仓库根目录）
├── samples/
│   └── indicators/MultiEma.fs   # 可直接导入的多均线 EMA 插件模板
├── spikes/
│   └── TqSdk.TableSpike/        # DataGrid/TableView 选型实验（非产品代码）
├── tools/
│   └── TqSdk.ReplaySoak/        # 1,000 quotes/s + 2h 行情/绘制 soak
└── tests/
    ├── TqSdk.Chart.Core.Tests/
    ├── TqSdk.Chart.Skia.Tests/
    ├── TqSdk.MarketData.Client.Tests/
    ├── TqSdk.Trading.Client.Tests/
    ├── TqSdk.Cache.Tests/
    ├── TqSdk.Catalog.Tests/
    ├── TqSdk.MarketData.Tests/
    ├── TqSdk.Indicators.Tests/
    ├── TqSdk.IndicatorHost.Tests/
    ├── TqSdk.StrategyHost.Tests/
    ├── TqSdk.Layout.Tests/
    ├── TqSdk.Table.Tests/
    ├── TqSdk.Desktop.Tests/
    └── TqSdk.Supervisor.Tests/
```

### 边界规则

- `Chart.Core` **禁止**引用 Avalonia、SkiaSharp 或网络库；保证可 headless 单测。
- `Chart.Skia` **禁止**处理输入、窗口、HTTP/WS；只接收不可变绘制状态。
- `Chart.Avalonia` **禁止**包含业务数据请求；只做控件、事件和屏幕坐标转换。
- `MarketData.Client` **禁止**引用任何 UI 程序集。
- `Cache`/`Catalog`/`MarketData` **禁止**引用 Avalonia；缓存和搜索必须可 headless 测试。
- `Indicators`（F#）**独立**于 `Chart.Core`，只接收 float 序列、返回序列/结果；
  不引用 Avalonia、SkiaSharp、网络或 UI。
- `Supervisor` **禁止**引用 Avalonia；通过事件/回调把状态交给 UI 层。
- `Desktop` 负责组合、生命周期和 UI 线程调度；网络线程不得直接操作控件。
- 所有 REST/WS DTO 放在 `TqSdk.Contracts`，避免各层重复定义协议。
- `TqSdk.Table` 只依赖 Avalonia，主题由宿主通过 `TableTheme` 注入；不得引用业务 DTO 或网络层。
- Desktop 的 UI 色值只能出现在 `AppTheme.cs`；图表库默认调色板与客户端 `AppTheme.Chart` 分离，客户端实际配色以 `AppTheme.Chart` 为准。
- 后续指标/策略不得直接访问渲染器或 UI；输入是 bar/序列，输出是序列或信号。
- F# DSL 暂缓；当前只做独立编译的 F# 插件，Desktop 不直接引用指标数学实现。

### 渲染路径

```text
Avalonia Render(DrawingContext)
  └─ context.Custom(ICustomDrawOperation)
       └─ TryGetFeature<ISkiaSharpApiLeaseFeature>().Lease().SkCanvas
            └─ TqChartRenderer.Render(...)
                 ├─ ChartLayoutEngine（pane/坐标轴布局）
                 ├─ ChartRangeCalculator（每个 pane 的可见价格范围）
                 ├─ 只遍历可见 bar 画蜡烛/成交量/线
                 └─ 十字光标和轴标签最后绘制
```

静态层（背景/网格/标题/分隔线/时间轴）已缓存为 `SKPicture`，按尺寸、主题、
可见区间价格范围做 key；十字光标、最新价标签和蜡烛/指标线在动态层绘制。
缓存最多 4 个图层，十字光标移动不会重录网格。

## 3. 构建、测试、运行

环境要求：

- .NET SDK 10.0.x（`net10.0`；Avalonia 12 模板默认 `net11.0` 会报 NETSDK1045）
- Linux 桌面（Fedora/Wayland 已验证）；Roboto/Noto Sans CJK 已作为 Avalonia 资源内嵌，Inter 由 Avalonia.Fonts.Inter 提供；支持 NativeAOT 发布
- node 已启动，REST 和 WS 使用同一个端口

```bash
cd board/native

dotnet build TqSdk.Board.Native.slnx
dotnet test  TqSdk.Board.Native.slnx

# 真实 node；默认 http://127.0.0.1:18081
TQSDK_NODE_URL=http://127.0.0.1:18091 \
  dotnet run --project src/TqSdk.Desktop

# NativeAOT 发布（启动不经过 JIT）
./scripts/publish_native_aot.sh linux-x64 artifacts/native-aot/linux-x64
./artifacts/native-aot/linux-x64/TqSdk.Desktop
```

如果需要 token：

```bash
TQSDK_NODE_URL=http://127.0.0.1:18081 \
TQSDK_NODE_TOKEN='<token>' \
  dotnet run --project src/TqSdk.Desktop
```

### 版本对齐（重要）

Avalonia 12.2.0 的 `Avalonia.Skia` 依赖 **SkiaSharp 3.119.4**。本 PoC 显式使用
同一版本，并加入 `SkiaSharp.NativeAssets.Linux`。如果把 `SkiaSharp` 升到 4.x，
运行时会报：

```text
The version of the native libSkiaSharp library (119.0) is incompatible
with this version of SkiaSharp. Supported versions are in the range [157.0, 158.0).
```

因此升级 Avalonia/SkiaSharp 必须成对验证原生资产，不能只改 managed 包。

### .NET 10 JIT 稳定性 workaround

本机 .NET 10.0.13 在高压 resize/重绘 + 新代码路径下曾出现分层 JIT 线程崩溃：

```text
LinearScan::getKillSetForCall(GenTreeCall*)
```

core 显示崩溃发生在 `libclrjit.so` 的分层编译线程，不是业务异常。Desktop 的
`runtimeconfig.template.json` 已显式关闭分层编译/PGO：

```json
"System.Runtime.TieredCompilation": false,
"System.Runtime.TieredPGO": false
```

关闭后同一组 24 轮「下单 + 反复 resize + 主题切换」压测稳定通过，UI 帧
p95 约 17.5ms。升级 .NET runtime 后应重新评估并移除该 workaround。

## 4. 指标插件进程

原生客户端不再引用 `TqSdk.Indicators` 的数学实现。所有指标（包括内置 EMA/BOLL/
RSI/MACD/ATR）都通过独立 `TqSdk.IndicatorHost` 加载 F# 插件并计算：

```text
Avalonia Desktop (NativeAOT)
  → TIP1 framed IPC
  → TqSdk.IndicatorHost (.NET JIT)
      → F# plugin assemblies
```

- 传输层：Linux UDS、Windows 命名管道；TIP1 协议不感知平台；
- host 与 Desktop 分离，插件崩溃/重启不影响 K 线和交易；
- 内置指标与用户插件使用同一个 `IIndicatorPlugin` 契约，客户端没有第二套指标数学；
- 指标结果异步缓存，图表先显示 K 线，指标结果返回后增量重建 scene；
- 插件目录 `~/.local/share/tqsdk/plugins/indicators/`（可用
  `TQSDK_INDICATOR_PLUGINS` 覆盖）。

### 源码导入

指标菜单中的“导入指标源码…”支持单个 `.fs`/`.fsx` 文件：

```text
用户源码
  → TqSdk.Indicator.Compiler（FCS，独立进程）
  → 内容哈希编译缓存
  → 安装 <id>.dll
  → 重启 IndicatorHost 并自动加入插件指标
```

也可以直接安装预编译 DLL。编译器路径可用 `TQSDK_INDICATOR_COMPILER` 覆盖；
常规启动和图表刷新不会加载 FCS。

指标菜单中的每个指标行右侧都有“设置”：
- 内置 EMA/BOLL/RSI/MACD/ATR：打开该指标的独立参数/输出配置；
- 用户插件：打开该插件的独立参数/输出配置，并可卸载。

输入参数按 descriptor 动态生成（Int/Float/Bool/Enum）；输出可单独设置可见性、
pane、线型（实线/虚线/点线）、粗细和颜色。颜色使用色块按钮 + 经典色板，
也支持自定义 `#RRGGBB`。设置保存到
`plugin-indicators.json`（可用 `TQSDK_PLUGIN_SETTINGS` 覆盖路径）。
不再提供“所有指标参数集中编辑”的全局窗口。

### 多均线模板

模板与使用说明：[`samples/indicators/README.md`](samples/indicators/README.md)。
可直接导入的通用模板：[`samples/indicators/IndicatorTemplate.fs`](samples/indicators/IndicatorTemplate.fs)；
多均线示例：[`samples/indicators/MultiEma.fs`](samples/indicators/MultiEma.fs)。

C# 指标模板解决方案：[`samples/indicators-csharp/`](samples/indicators-csharp/README.md)
（`TqSdk.Indicator.CSharp.Template.slnx`，含插件工程和 contracts；客户端
“导入指标插件…”可直接选择编译后的 DLL，也支持
`TqSdk.Indicator.Compiler --dll` 命令行安装）。

C# 策略模板解决方案：[`samples/strategies-csharp/`](samples/strategies-csharp/README.md)
（`TqSdk.Strategy.CSharp.Template.slnx`，构建后把 DLL 放入用户策略目录）。

策略工作台：独立“策略”页面，支持普通合约/主连 KQ.m@/指数 KQ.i@；配置面板
高度可拖动。用户侧只有两个模式：

- **回测**：本地模拟账户，初始资金可改（默认 10,000,000），日历 + 24 小时
  时间滚轮选择起止时间；到区间末尾/最新数据自动停止，生成收益、年化、
  最大回撤、夏普、胜率、盈亏比等汇总并自动切到“回测汇总”tab；
- **实盘**：从 vault 选择已启用的 CTP 直连或 TQ TD 账户，经 node `/order`
  真实报单；启动需确认，运行后手动停止；仍受
  `TQSDK_ALLOW_STRATEGY_LIVE=1` 保护。

回测按极速/快速/标准/慢速逐根回放，K 线/成交/日志/权益运行中持续刷新；
运行中图表只渲染最近 600 根以控制刷新开销；回测结束后切换为完整区间
（默认最多 50,000 根，`TQSDK_BACKTEST_MAX_BARS` 可调），可一路向左拖动回看起始日。
合约、参数、周期、模式/账户、回测区间、初始资金和回放速度写入
`strategy-workbench.json`（`TQSDK_STRATEGY_STATE_PATH` 可覆盖），重启自动恢复。
自动化回归：`TQSDK_OPEN_STRATEGY_PAGE=1 TQSDK_SELFTEST_STRATEGY_BACKTEST=1`
（配合 `TQSDK_SELFTEST_STRATEGY_SYMBOL`/`BACKTEST_START`/`END`/`PERIOD_NS`/`OUTPUT`）
会在回测结束后依次切到日志/意图/成交/委托/权益/回测汇总，统计真实生成的
`ListBoxItem`/`TableViewRow` 数量并写入 `monitorTabs`（格式 `页签 实际/数据`），
用于捕获 NativeAOT 下隐藏页签只渲染一行的回归；任一行未生成时 `ok=false`。
追加 `TQSDK_SELFTEST_BACKTEST_REPEAT=1` 会在同一次启动中连续回测两次，
校验第二次完成后仍自动切到“回测汇总”（`autoSelectedSummary=true`）。
`TQSDK_SELFTEST_BACKTEST_EDGE=stop|empty|limit` 分别覆盖中途停止后不再喂 bar、
周末空区间进入 `Faulted`、以及达到 `TQSDK_BACKTEST_MAX_BARS` 上限时在日志中
提示“已保留最近区间”。
成交/委托已改为完整表格（datetime、合约、方向、开平、手数、价格、
平仓盈亏、手续费），权益图有坐标轴并支持绝对权益/百分比切换。账户启用后，
每天 08:30/20:30 自动重连，覆盖日盘/夜盘结算后的恢复。插件管理窗口统一
处理指标与策略的导入、清单、哈希 allowlist、签名状态和卸载。

F# 策略模板解决方案：[`samples/strategies-fsharp/`](samples/strategies-fsharp/README.md)
（`TqSdk.Strategy.FSharp.Template.slnx`；StrategyHost 已随包提供 `FSharp.Core.dll`）。

`scripts/package_plugin_templates.sh` 会生成四个独立模板 zip（contracts 已复制
进去），release 流水线构建校验后上传到对应 tag 的 Release assets。
语言与契约决策见 [`../../docs/ADR-0002-PLUGIN-CONTRACTS.md`](../../docs/ADR-0002-PLUGIN-CONTRACTS.md)，
策略插件指南见 [`../docs/STRATEGY_PLUGINS.md`](../docs/STRATEGY_PLUGINS.md)。

- 6 条 EMA，周期参数 `period1..period6`，默认 5/10/20/60/120/200；
- 6 个输出 `ema1..ema6`，可分别配置显示/线型/粗细/颜色；
- 只依赖 `TqSdk.Indicator.Contracts` 和 FSharp.Core，编译器不会引入
  `TqSdk.Indicators`；
- 复制后修改 namespace、插件 id 和参数即可导入。

### 数据

- REST：`GET /kline/{symbol}/{duration_ns}?limit=...&width=...`
- WS：`/stream?account=...&encoding=json&token=...`
- 订阅帧：`{"op":"subscribe","symbols":[...],"klines":[...],"topics":[...]}`
- snapshot/diff 的 `data.quotes` 是**字段级稀疏 diff**；`QuoteBook` 对显式 null
  也保留旧有效值，与 Web 端 `mergeQuote` 的行为一致。
- WS 客户端有 20s ping、指数退避重连和 release 订阅；当前 PoC 只订阅一个合约。
- 刷新策略：后台线程只更新 `QuoteBook`；UI 每 250ms 采样一次并更新最后一根
  K 线，避免每 tick 触发 Avalonia 布局/绘制。

### 图表

- `ChartViewport`：`StartIndex + VisibleCount` 的逻辑坐标，滚轮缩放的锚点索引
  保持不变；平移后 clamp 在数据范围内。
- `ChartLayoutEngine`：按 pane 权重分配高度，预留 66px 价格轴、24px 时间轴。
- `PriceScale` / `TickMath`：价格到 y 的映射和 nice-number 刻度。
- `ChartRangeCalculator`：主图取 high/low，成交量取 0..max(volume)，子图取序列
  有限值；所有 pane 都加 6% padding。
- `TqChartRenderer`：只遍历 `VisibleRange`，用 `SKPaint`/`SKFont` 直接画；
  当前每帧创建绘制对象，后续做缓存。
- 价格轴固定显示在右侧；时间标签固定按 UTC+8 格式化（中国期货没有 DST，
  暂时用 fixed offset，后续接入交易日历）。

## 5. 实测性能

测试环境：Fedora 44 / KDE Wayland，.NET 10；K 线行为 Debug 测试画布，
启动/表格行为 Release JIT 与 NativeAOT。数值用于同机版本对比，不是跨机器 SLA。
完整方法、原始数据和复现命令见 [NATIVE_PERF.md](../docs/NATIVE_PERF.md)。

| 场景 | 结果 |
|---|---|
| 20,000 根总数据、180 根可见、4 pane | 首帧约 32ms，预热后 0.92–3.3ms |
| 20,000 根总数据、2,000 根可见、4 pane | 首帧约 36ms，预热后约 5.0ms |
| 真实 node：600 根、180 根可见、4 pane | UI 实测 1.62–3.29ms |
| `QuoteBook` 100,000 次稀疏 diff 合并 | 约 37.9ms（约 2.6M 次/秒，不含解析/UI） |
| 真实 node 28,486 合约刷新 + 索引构建 | 约 2.2s（含 REST/缓存/拼音索引） |
| 28,486 合约 `lwg2701` 搜索 | 约 9ms，`SHFE.rb2701` 排第一 |
| 单元/渲染测试 | 293 项常规门禁通过；3 项性能用例单独运行通过，CI 中为 advisory |
| 压力测试：下单 + resize + 主题切换（16 轮） | 无崩溃，帧 p95 约 17.5ms |
| 启动→首条行情（Release JIT / AOT） | 3.19s / **0.364s** |
| 启动→页面恢复（Release JIT / AOT） | 3.11s / **0.627s** |
| 稳态 RSS（Release JIT / AOT） | 335.3MB / **282.4MB**；AOT 客户端 ELF 约 62MB |
| NativeAOT 完整 bundle（含 host/compiler） | 约 386MB，编译器和 FCS 只为导入源码所需 |
| 10,000 行 NativeAOT TableView + 12,000 次更新 + 步进滚动 | 帧 p50 17.26ms / p95 17.55ms / p99 17.69ms，滚动到 4,909 行 |
| 图表 DPR 1.0 / 1.25 / 1.5 / 2.0（600 根可见） | p50 2.34 / 3.58 / 3.94 / 5.18 ms |
| SKPicture 静态层复用（600 根可见） | p50 2.15ms（无缓存 2.26ms） |
| NativeAOT 10k 行虚拟滚动 600 帧 | 排序 8.12ms，滚动 p95 <0.01ms，RSS 9.2→14.7MB |
| 1,000 quotes/s 2 小时回放 | p50 3.41ms / p95 4.35ms / p99 4.83ms，RSS +4.04% |

首帧包含字体/绘制对象初始化；后续帧才是稳态。B1/B2 见 `board/docs/NATIVE_PERF.md`；
真实双屏热插拔仍待物理多显示器环境。

## 6. 已知限制 / 未实现

- Desktop 已有 sim 下单闭环、三键下单、默认交易页行情/盘口、K 线历史回溯、自选多标签/列顺序/列宽持久化、工作区表格排序/列宽/显隐持久化、盘口/分笔/持仓/委托/成交、合约列表/期权 T 型报价标签页，以及自研递归布局的首页与自定义页面、顶栏多账户切换、表格复制/CSV 导出、
  算法下单/任务列表、全局搜索（合约直达图表/下单板，账户/资金汇总/结算/转账/
  期权/交易页命令直达）、期权页布局持久化与主题联动；
  支持浮动组件通过标题栏菜单移动到其他页面；已补基础绘图工具（水平线/趋势线/斐波那契/文字，支持持久化）、价格轴拖动缩放和 ATM IV 期限结构窗口。
- C# supervisor、指标 host、策略 host、插件签名/信任 UI 均已接入并 AOT 打包；
  策略 Sim/Live 已接 node 下单与撤单，但真实柜台成交仍以 SimNow/TQ 可用
  前置和交易时段验收为准，本机不宣称真实成交通过。
- 内置指标已有 EMA/BOLL/RSI/MACD/ATR/Donchian，已通过独立 IndicatorHost 统一加载；
  源码导入会经 FCS 编译安装；插件参数、输出覆盖和卸载已接入，
  仍没有 F# DSL 和插件签名/信任 UI。
- 客户端缓存/目录搜索已接入 Desktop（缓存管理窗口、合约目录/搜索）。
- 样式 token 已集中到 `TqSdk.Ui/UiTokens.cs`（字体、字号、控件/表格高度、
  明暗配色、指标色、期权页默认值）；初始布局集中在 `InitialLayouts.cs`。
- WS 只支持 JSON，不支持 msgpack；重连/批量策略只做了基础版。
- 十字光标价格标签固定在 pane 右侧；还没有拖动价格轴、锁定/隐藏指标等高级交互。
- 没有 pixel-perfect 复刻 Web CSS；这是有意为之：原生控件 + 自绘图表优先。
- 当前 Web/Tauri 仍是稳定可用版本；原生线在达到通过标准前不替换它。

## 7. 下一阶段

1. `TqSdk.Table` 生产封装已完成（排序、列宽/显隐/排序持久化、行操作、筛选），
   DataGrid Spike 结论见 [../docs/NATIVE_TABLE_SPIKE.md](../docs/NATIVE_TABLE_SPIKE.md)。
2. 自定义页面已迁移到自研 `TqSdk.Layout`（页面存储 + 组件工厂 + 切分/浮动 + 保存/恢复）；
   下一步把主终端外层固定布局也迁到 `PanelLayoutView`，方案见
   [../docs/NATIVE_WORKSPACE.md](../docs/NATIVE_WORKSPACE.md)。
3. 深/浅主题已完成并接入图表、自研布局、交易表；继续补跨页面浮动停靠、多显示器约束。
4. 指标改为逐项“设置”：参数、输出可见性/pane/线型/粗细/颜色和卸载均已接入；
   内置指标与用户插件共用 descriptor 配置；下一步补签名/信任、每插件进程隔离和策略 host。
5. 指标源码导入已支持 FCS 编译缓存、完整性清单、哈希白名单和 ECDSA 签名信任；支持独立 StrategyHost 事件→意图框架；后续补信任 UI、策略 UI 和更强进程隔离。
6. 静态图层已缓存为 `SKPicture`；继续观察更大可见区间/混合 DPR 的收益。
7. 策略框架使用独立 `TqSdk.StrategyHost`，插件只产生意图，不直接下单；
   指标阶段不提前引入交易能力。
