# 原生自定义页面与组件布局

> 状态：自研 `PanelLayoutView` 已接管主页面、右栏和自定义页面；
> 顶层固定标签为交易/合约列表/期权，自定义页面通过“新页面”动态创建并重启恢复。
> 目标：复刻快期 3 一类的“自定义页面 + 添加组件 + 拖拽布局 + 保存/恢复”能力。
>
> **2026-11-26 更新：Dock.Avalonia 已从产品代码和解决方案中完全移除。**
> 当前页面布局由 `TqSdk.Layout` 自研引擎负责，见 `NATIVE_LAYOUT.md`；
> 本文的 Dock 选型、Spike 和早期接入记录仅作历史参考。

## 1. 结论

**可以实现，而且原生客户端比 Web 更适合做这种工作区。**

历史方案（已废弃）：曾评估直接采用 `Dock.Avalonia 12.2.0` 系列：

- `Dock.Avalonia`：停靠容器、拖拽、分割、标签页、浮动窗口；
- `Dock.Model.Mvvm`：RootDock / ProportionalDock / ToolDock / DocumentDock / Tool / Document 模型；
- `Dock.Serializer.SystemTextJson`：布局 JSON 持久化；
- `Dock.Avalonia.Themes.Fluent`：与当前 Fluent2 主题配套；
- MIT 许可，版本线与 Avalonia 12.2.0 对齐。

但 Dock 把页面模型、视觉树、序列化和浮动层绑定在第三方 Dockable 模型上，
与“页面树可独立测试/迁移、组件生命周期可控”的目标冲突。最终改为自研
`TqSdk.Layout`，Dock 相关包、主题资源和 Spike 均已删除。

## 2. 产品模型

### 页面

用户可以：

- 新建/重命名/复制/删除页面；
- 在页面之间切换；
- 每个页面有独立的组件布局和停靠状态；
- 页面可以恢复默认布局；
- 页面布局 JSON 带 schema 版本。

页面不是工作区里的 Dock 标签页，而是**更高一层的 workspace 页面**：

```text
Workspace
├── activePageId
├── pages[]
│   ├── id
│   ├── name
│   ├── layoutJson
│   └── updatedAt
└── schemaVersion
```

存储位置：

```text
~/.local/share/tqsdk/board/workspaces/
├── index.json
└── pages/
    ├── <page-id>.layout.json
    └── ...
```

`index.json` 损坏时回退到默认页面；单个页面布局损坏时只回退该页面，不阻塞整个客户端。

### 组件

第一版可添加组件：

| WidgetId | 内容 |
|---|---|
| `chart` | K 线 + 指标 + 十字光标 |
| `watchlist` | 自选/搜索 |
| `order-ticket` | 下单板 |
| `positions` | 持仓表 |
| `orders` | 委托表 |
| `trades` | 成交表 |
| `order-book` | 五档/十档（后续） |
| `trade-tape` | 成交明细（后续） |
| `account` | 权益/可用/保证金摘要 |

每个组件必须：

- 有稳定 `WidgetId`；
- 由 `IWidgetViewFactory` 创建 View；
- 不直接持有全局单例；
- 使用共享的数据服务（缓存、行情、交易状态）；
- 页面切换/布局重排时不重建业务数据，只重建视图。

## 3. Dock 布局结构

默认布局贴近当前 Web Board：

```text
RootDock
└── ProportionalDock (Horizontal)
    ├── ToolDock (left)  -> Watchlist
    ├── ProportionalDock (Vertical)
    │   ├── DocumentDock -> Chart
    │   └── DocumentDock -> Positions / Orders / Trades tabs
    └── ToolDock (right) -> OrderTicket
```

用户可以：

- 拖组件到左/右/上/下/中央；
- 拆分为左右/上下；
- 合并为标签页；
- 拖出为浮动窗口；
- 调整 split 比例；
- 关闭组件；
- 从组件面板重新添加。

## 4. 布局持久化

- 使用 `Dock.Serializer.SystemTextJson` 序列化 `IRootDock`。
- 写入前保存 version、pageId、updatedAt。
- 读取时：
  1. 解析 index；
  2. 校验 schema；
  3. 反序列化 Dock layout；
  4. `factory.InitLayout(layout)`；
  5. 对缺失/未知 widget 使用占位组件，不抛到 UI；
  6. 失败则加载该页面默认布局。
- 页面复制直接复制 layout JSON，不共享可变 dock 对象。
- 浮动窗口位置要按显示器工作区 clamp，防止换显示器后窗口不可见。

## 5. 组件添加 UI

- 顶栏「布局」菜单：
  - 添加组件
  - 保存布局
  - 恢复默认
  - 页面管理
- 「添加组件」是组件面板（类似 VS Code 命令面板/快期 3 组件库），不是简单下拉：
  - 分类：图表、交易、行情、账户；
  - 显示组件名称、说明、当前是否已存在；
  - 点击后添加到当前活动 Dock 区域，或拖到目标区域。
- 页面栏：
  - 页面标签；
  - `+` 新建；
  - 右键重命名/复制/删除/恢复默认；
  - 拖动页面标签排序。
- 自定义页面默认隐藏页面工具栏，进入自研布局后可直接切分/拖拽；
  - 顶部「新页面」进入自定义页面；
  - 编辑时显示拖拽手柄/关闭按钮/添加组件；
  - 完成后保存/取消。

## 6. 性能约束

- 非活动页面只保留 layout JSON，不保留整棵 Avalonia 视觉树。
- 页面切换时只实例化当前页面的视图。
- 图表组件数量限制（默认每页最多 1 个主图表；未来可允许多图表但限制 4 个）。
- 页面总组件数限制，默认 16。
- 使用 Dock 的 deferred content / content caching，避免标签切换重建昂贵控件。
- 组件视图使用共享的 `MarketDataRepository`、`TradingBook`、`QuoteBook`，不复制网络连接。
- 布局拖拽/浮动窗口期间暂停行情更新合并到 UI 的刷新，结束后一次刷新。

## 7. 实现阶段

### 阶段 A：Dock Spike

- 新建 `spikes/TqSdk.WorkspaceSpike`；
- 验证 DockControl + Fluent2 + JSON save/load + 浮动窗口；
- 评估与当前 Skia 图表控件的兼容性；
- 记录性能/内存/拖拽手感。

### 阶段 B：页面与组件注册

- `TqSdk.Workspace`（或 `TqSdk.Desktop.Workspace`）：
  - `WorkspacePage`、`WorkspaceIndex`、`WorkspaceStore`；
  - `WidgetCatalog`、`WidgetDescriptor`；
  - `IWidgetViewFactory`；
  - schema 校验与迁移。
- 单元测试覆盖：
  - 页面增删改查；
  - 页面复制；
  - 布局 JSON 损坏回退；
  - 缺失 widget 回退；
  - 路径/版本迁移。

### 阶段 C：接入主终端

- 已用自研 `PanelLayoutView` 替换固定四区布局；
- 默认布局保持：
  - 左侧自选；
  - 中央图表；
  - 右侧下单板；
  - 底部持仓/委托/成交；
- 保留当前顶栏/页脚；
- 自定义页面入口、组件面板、页面标签。

### 阶段 D：验收

- 页面切换不重连 node；
- 布局保存/恢复准确；
- 浮动窗口/多显示器正常；
- 2 个页面、每页 8 个组件、10k 表格滚动仍可用；
- 拖拽/缩放时不再出现此前的严重卡顿。

## 8. 风险与对策

| 风险 | 对策 |
|---|---|
| Dock 布局更新导致图表/表格控件销毁重建 | 稳定 widget 缓存 + deferred content；布局提交时只重排视图，不重建数据服务 |
| Dock 库版本与 Avalonia 12.2 不匹配 | 锁定 Dock 12.2.0；加入启动冒烟和 NuGet 版本校验 |
| 用户把布局拖坏 | 每页默认布局可恢复；index/layout 双份损坏回退默认；版本迁移 |
| 浮动窗口跨屏丢失 | 恢复时按当前屏幕工作区 clamp 几何 |
| 多页面内存增长 | 非活动页面只保留 JSON；组件视图按页面懒加载 |
| 过度自由度影响交易效率 | 默认固定布局 + 明确进入编辑模式；提供布局模板 |


## 9. Spike 结果（2026-11-25，已删除）

历史 Spike 曾位于 `board/native/spikes/TqSdk.WorkspaceSpike`，随 Dock 移除一并删除：

- Dock.Avalonia 12.2.0 + Fluent 主题正常启动；
- 左侧自选、中央自绘图表、右侧下单、底部持仓/委托/成交标签页可停靠；
- 拖动分割条、标签页切换、添加图表组件可用；
- 自绘 `TqChartControl` 作为文档内容正常绘制；
- 布局 JSON 序列化/反序列化通过自测：

```text
workspace_selftest_ok widgets=13 bytes=13696
```

重要发现：

- `Dock.Model.Avalonia` 的模型带 Avalonia `Resources` 等属性，默认 `DockSerializer` 恢复会失败；
- 布局持久化应使用 `Dock.Model.Avalonia.Json.AvaloniaDockSerializer`；
- 生产实现优先使用 `Dock.Model.Mvvm` + `ContextLocator` + DataTemplate，业务组件只序列化稳定 widget id/context，不序列化控件树。

生产接入仍需完成：页面管理、组件面板、默认布局迁移、浮动窗口边界、真实交易数据绑定。


## 10. 生产工作区窗口

Desktop 已新增「布局」入口，打开独立 `WorkspaceWindow`：

- `PanelLayoutView` 自研布局引擎（不再使用 `DockControl`）；
- 自选/图表/下单/持仓/委托/成交作为真实组件（共享主窗口的行情、交易和状态数据）；
- 页面下拉、新建/重命名/复制/删除；
- 添加组件菜单；
- 保存布局、恢复默认；
- 每页布局保存到 `$XDG_DATA_HOME/tqsdk/board/workspaces/pages/<page-id>.layout.json`；
- 页面索引保存到同目录 `index.json`；
- 关闭窗口时自动保存；
- `WorkspacePageStore` 有 6 个单测覆盖默认页、保存/加载、增删、重命名、损坏索引回退、缺失布局。

工作区组件已完善：五档盘口点击带入价格、行情信息、分笔成交、自选实时涨跌、三键下单、价格类型/FAK/FOK、预检、全撤、平当前、持仓反手/平仓。

已支持浮动组件通过标题栏“移动到页面”菜单跨页迁移并持久化；仍待做：主终端默认布局迁移至自研引擎后的完整回归、浮动窗口多显示器 clamp、组件数量限制、组件标题/样式进一步对齐快期 3。

## 11. 交易表、交易闭环与双主题（2026-11-25）

### 交易表

新增 `TqSdk.Table`（只依赖 Avalonia，不依赖业务层）：

- `TableSortState`：单列三态排序（升序 → 降序 → 取消），稳定排序，数值/字符串/null 统一比较；
- `TableLayoutStore`：按表 id 持久化列宽、显隐、排序列到工作区根目录 `tables.json`，原子写入；
- `TradingTableView<T>`：基于虚拟化 `TableView`，支持点击表头排序、列宽拖动、列显隐选择、行双击、右键菜单、工具栏筛选、空态；可选行拖动排序（`CanReorderRows`）；
- 表头使用纯文本 `Header` + 表级指针命中排序，不把 Control 塞进 Header，避免布局重排时 visual parent 冲突；
- `TableTheme` 由 Desktop 注入，和 `AppTheme` 共享同一组刷子，主题切换时表格即时重绘。

工作区表格现状：

- 持仓：合约/方向/手数/今仓/昨仓/开仓均价/最新价/保证金/浮动盈亏/操作（反手/平/移）；
- 委托：时间/订单号/合约/方向/开平/价格/手数/剩余/类型/状态/操作/消息，状态按错误/活动/结束着色；
- 成交：时间/成交号/订单号/合约/方向/开平/价格/手数/手续费；
- 行双击联动图表，右键菜单支持打开 K 线、撤单、反手、平仓、移仓、复制编号；
- 工具栏「仅活动」「仅当前合约」筛选，行数实时更新；
- 移仓对话框贯通 `POST /positions/roll`，顶栏也提供当前合约移仓入口。

### 主题

- `AppTheme` 是 Desktop 的唯一颜色来源：UI 刷子、`TableTheme`、`AppTheme.Chart` 图表调色板都在此定义；
- 资源以共享 `SolidColorBrush` 实例注册到 `Application.Resources`，XAML 用 `{StaticResource Tq...}`，切换时原地改 Color，已创建控件无需重建；
- Fluent 的 `RequestedThemeVariant`、图表 palette 同步切换；
- 顶栏「浅色/深色」按钮或 `Ctrl+T` 实时切换；偏好写入 `~/.local/share/tqsdk/board/ui.json`；
- 图表：上涨空心红 K，下跌/成交量暗色 `#00F1F1`、亮色 `#009E9E`；上涨/下跌、坐标、网格、十字光标全部随主题切换；
- 单测：`ThemeTests` 校验暗/亮图表色值、`TableTheme` 共享刷子，并扫描 Desktop/Chart 源码禁止散落 `#RRGGBB`。

### 顶层标签页与行情浏览（2026-11-25 追加）

- 主窗口新增 `MainTabs`：交易 / 合约列表 / 期权 + 动态自定义页，支持 `Ctrl+1..4`；
- 合约列表支持 28k 合约搜索、到期/类型/持仓格式化、双击打开图表；
- 合约列表为两级标签（全部合约/主连/指数/交易所 → 品种），仅展示期货；
  期权（含 FUTURE_OPTION）、组合、现货、标的指数和大商所月均合约（`DCE.*F`）统一隐藏；
- 合约列表 `TableViewCell` 统一设置 `VerticalAlignment=Center`，英文合约代码/月份
  不再贴顶；
- 期权页加载 411 个品种，按最近到期与标的价附近 60 档行权价展示**原生 T 型报价**
  （CALL 左 / 行权价中 / PUT 右，含最新/涨跌/IV/成交量/持仓/Delta），并提供 ATM IV 期限结构窗口（按到期日聚合 ATM CALL/PUT 平均 IV），
  并自动把链内合约加入 WS 订阅；
- 自定义页面作为顶层 TabItem 承载 `WorkspaceView`，无需静态“自定义布局”入口；
- 自定义标签支持鼠标拖拽重排，静态交易/合约列表/期权固定在最左；拖拽顺序写入 index.json；
- 自选列表滚轮切合约、图表 `Ctrl+滚轮` 切周期、副图分隔线拖拽已接通。

### 稳定性

- 关闭 .NET 10.0.13 分层编译/PGO（`runtimeconfig.template.json`）规避 `libclrjit` 崩溃；
- 已通过 16 轮「下单 + resize + 主题切换」压测与 24 轮「下单 + resize」压测，无崩溃，UI 帧 p95 约 17.5ms；
- 工作区布局序列化/恢复自测可用（`TQSDK_SELFTEST_LAYOUT` 落盘，`TQSDK_BLOTTER=orders|trades` 便于验收截图）。


## 11. 当前实现补充（2026-11-26）

- 主页面、交易右栏、自定义页统一使用 `PanelLayoutView`，Dock 依赖已彻底移除；
- panel 无标题栏：悬停显示右上角关闭 `×`，右键菜单为“向右切分/向下切分/浮动/清空（保留空位）/关闭 panel”；
- “关闭 panel”会删除布局节点并折叠单孩子 split；“清空”保留 empty 槽位；
- 浮动组件使用页面内 MDI 卡片（`FloatingPanelCard`），不再创建独立 OS 窗口。
  卡片标题条可拖动，拖到空白 panel 松开时按卡片中心命中目标 panel 并停靠；
  关闭卡片会销毁组件，停靠后源 slot 保持为空；
- 顶部“组件”菜单和自定义页“组件”菜单均优先填充选中的 empty panel，
  选中非空 panel 时在右侧切分新 panel；
- 预构建控件只能绑定一次：浮动/停靠后，原 panel id 的空槽再次添加同类型组件
  会走通用控件工厂，避免 “Control already has a parent”；
- 自选升级为多标签共享模型（`WatchlistManager`）：
  - 每个 `WatchlistView` 可独立选择标签，主窗口/自定义页/浮动卡片共享标签数据；
  - 新增、删除、重命名标签立即写入 `watchlist.json`（v2，兼容旧数组格式）；
  - 每个标签使用独立 `TableId = watchlist-<id>`，列宽、列顺序、排序、显隐写入
    `tables.json`；表头拖动换列、拖动列边界调宽；
  - 合约行可直接上下拖动调整顺序，落点按目标行上半/下半判断插入位置，顺序
    通过 `ObservableCollection.Move` 立即写入 `watchlist.json`；排序/筛选激活时行拖动关闭；
- 客户端日志改为有界队列异步写入（`AppLog`）：单后台线程负责 stderr/文件，
  队列满丢弃并记录 dropped 计数；`TQSDK_LOG_QUEUE` 可调容量。

## 12. 首页布局 / 分时 / 空格折叠（2026-11-26 补充）

- 首页 `main-trade-v3` 结构：窄自选；右侧上半为图表 + 行情信息/盘口/分笔成交竖排；
  下半为交易面板 `trade-bottom`（左持仓/委托/成交，右三键下单）；
- 空格快捷键针对 `trade-bottom` split 子树，整块交易面板一起折叠/展开；
- 分时模式使用 1m bar、价格/均价线，默认视口只显示最新交易日；滚轮缩小到
  1200+ 根时可看到多日，拖到左边继续加载更早历史；
- 静态“自定义布局”页已删除；“新页面”创建页面并持久化，重启恢复为顶层 TabItem；
- 自定义页不在顶层标签内显示旧的页面选择工具栏（`showToolbar:false`），
  页面重命名通过顶层 TabItem 右键菜单完成。

- 自选输入框已改为 `AutoCompleteBox`：输入代码/中文/拼音/简称后异步查询 catalog，
  显示候选下拉，选中即加入当前标签；“+”按钮直接聚焦输入框。
- 主页 splitter 拖动权重在下一 UI tick 读取最终布局后写回模型；窗口关闭时显式
  `SaveMainPageLayout()`，避免拖动后立刻退出导致旧权重文件。

- 合约搜索增加 token 化：产品代码/中文名/拼音/月份/指数/主连后缀分别组合。
  例如 `mazs`、`mazl`、`jczs`、`jczl`、`ma705`、`ma2705`、`jiachun705`；
  普通合约也支持从 `InsId` 的 701 与中文名 2701 两种月份写法。

- K 线十字光标移到某根 K 线时，主图左上角标题下方显示该 K 线的
  时间、开/高/低/收、涨跌、振幅和成交量；左键拖动/缩放时随光标更新，
  移出图表后消失；格式化逻辑在 `ChartHoverInfo`，渲染在 `DrawHoverBarInfo`。
- 字体资源随 Desktop 程序集内嵌：`Assets/Fonts/Roboto-Regular.ttf`、
  `Roboto-Medium.ttf`、`NotoSansCJK-Regular.ttc`；Inter 由
  `Avalonia.Fonts.Inter` 提供。目标机不需要预装 Roboto/Noto 才能显示中文。
  字体族回退顺序为 `Roboto, Inter, Noto Sans CJK SC`，不使用 monospace；
  字号/控件高度等统一来自 `TqSdk.Ui.UiTokens`，深色主题用 Regular、浅色用 Medium。
- 盘口/分笔表头列分隔条为 4px 透明命中区；列宽写入 `MarketColumnStore`
  (`market-columns.json`)，跨重启恢复。

- 自定义顶层页签右键菜单支持重命名、上移/下移、删除；页面顺序写回
  `index.json`，删除前先抑制已卸载 View 的延迟保存，避免复活已删除页。
- `Ctrl+W` 关闭当前选中 panel；没有选中 panel 时不动作，避免误删。
- 窗口几何恢复后按当前显示器工作区 clamp；`Screens.Changed` 时重新校正。
- NativeAOT：`scripts/publish_native_aot.sh` 产出 self-contained ELF；
  窗口/自选/页面/表格/主题 JSON 使用 source-generated metadata，避免 AOT
  下的 reflection serialization 被禁用。

## 13. 期权页持久化与合约列表过滤（本轮）

- 期权页顶部 T 型报价与收益曲线宽度、上下比例、双 K 线比例、周期索引、
  收益范围/IV/天数、三级选择与已勾选组合腿（合约、买卖方向、手数）都写入
  `options-page.json`；可用 `TQSDK_OPTIONS_PAGE_PATH` 覆盖。启动后在期权链加载完成时恢复，
  只恢复与当前标的匹配且仍存在于新期权链中的腿；切换标的会清空旧组合，避免错位；
- payoff 面板默认宽度按 T 型报价:payoff = 3:1 自动计算，窗口缩放会重新分配；
  旧版文件通过 `schemaVersion=2` 迁移为自动宽度。手动拖动后保存固定像素，但会保证
  T 型报价至少 `MinQuoteWidth=840`，否则 18 个数据列会一起被压扁到只剩省略号；
- T 型报价 CALL/PUT 两侧各有“买/卖”两列，可构造多空期权组合；复选框列宽 32px，
  行内字号统一调大一档，平值行整行加粗；上下补半屏空白，使平值行真正滚到视口中央，
  用户滚轮/拖动滚动条后不再自动回中；
- 收益曲线支持逐腿手数、多空方向、最大亏损水平线和 0 轴上的盈亏平衡点；
  面板右上角“一键买入”（全为多头）或“一键建仓”（含空头）按腿方向以对价报开仓单，
  规划阶段缺价格/交易所则整组拒绝，执行后按成功腿数汇总，不伪装成全部成功；
- 合约列表的 `ContractBrowser` 只保留 `FUTURE`/`FUTURE_CONT`/`FUTURE_INDEX`
  （空 class 兼容旧缓存），并在 `Exchanges`/`Products`/`Apply` 三处统一应用，
  防止组合、期权、现货和月均合约从任一入口泄漏；
- 全局键盘输入直接进入顶栏搜索：Enter 搜索并切换图表/下单板；
  若按下前焦点在自选面板内，则同时把合约加入当前自选标签。

## 14. 列表打磨、多账户、结算/银期（2026-11-29）

- 合约列表从原始 `TableView` 改为 `TradingTableView<ContractRow>`：列宽/显隐/顺序/
  排序持久化，复制/CSV 导出可用；`RefreshContractQuotes` 只刷新当前筛选前 500 个
  已订阅合约，搜索 Enter 打开首个结果；
- 期权页新增 10/20/30/60/120 档位选择，加载与 WS 订阅只覆盖最近 N 档；希腊值列
  可隐藏，档位与列显示写入 `options-page.json`；
- 账户管理器：CTP/TQ 账户增删改、分组/标签、启用、银期转账开关、启动/停止/
  测试连接；本地凭据在 `TqSdk.Accounts` AES-256-GCM 保险箱；
- 每账户独立 `tqsdk-gw`：随机回环 TCP、0600 配置、状态目录/日志按账户隔离，
  node 通过 `POST/DELETE /accounts` 动态注册；主账户不可删除；
- 账户汇总窗口：总权益/可用/保证金/浮盈/手续费，逐账户/净敞口切换；净敞口只
  聚合展示，不修改账户明细；
- 结算单窗口：按交易日查询/确认状态/确认、本地文本归档、复制/导出；
- 银期转账窗口：银行/签约账户/余额/转入/转出/流水；仅 CTP 账户且显式开启，
  二次确认，幂等键 + 超时不确定时禁止自动重试；node 支持
  `TQSDK_TRANSFER_MAX_AMOUNT` / `TQSDK_TRANSFER_DAILY_LIMIT`；
- 多显示器 clamp 改为按最大交集工作区选择，DPR 1.0/1.25/1.5/2.0 图表有测试基线；
  图表静态层缓存为 `SKPicture`；
- 真实 CTP 结算/转账验收受当前 SimNow 前置不可达阻塞，不能标记 PASS；详见
  `docs/MULTI_ACCOUNT_CLIENT.md`。
