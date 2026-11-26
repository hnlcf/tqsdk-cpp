# 原生页面布局：TqSdk.Layout

> 状态：自研布局模型与 `PanelLayoutView` 已落地，主交易页、交易页右栏和
> 自定义页面全部使用自研引擎。组件无标题栏，仅保留深红色 1px 分隔线；
> 右键菜单提供切分/浮动/清空/关闭，顶部工具栏的“关闭”作用于当前选中 panel。
> 浮动组件使用窗口内 MDI 卡片，不创建独立 OS 窗口；拖动卡片标题条到
> 空白 panel 松开即可填充。

## 1. 为什么自研

早期评估过 Dock.Avalonia（能覆盖大部分需求），但它把“页面模型、视觉树、序列化、
浮动窗口”绑定在一个第三方 Dockable 模型里；该依赖已于 2026-11-26 完全移除。项目需要：

- 组件标识与业务上下文解耦；
- 页面树可独立测试、序列化、版本迁移；
- 浮动窗口关闭时明确销毁组件，而不是由 Dock 隐式管理；
- 后续 F# DSL / 策略生成的布局也能直接写同一棵树。

因此选择 `TqSdk.Layout`：只依赖 Avalonia 基础控件，不依赖 Dock。

## 2. 模型

```
PageLayout
 ├─ Root: LayoutNode?
 └─ Floating: PanelLayoutNode[]

LayoutNode
 ├─ PanelLayoutNode { Id, Component, Title }
 └─ SplitLayoutNode { Orientation, Children[] }
                      LayoutChild { Node, Weight }
```

- `component` 是组件类型键，例如 `chart|watchlist|quote|tape|order-book|order-ticket|positions|orders|trades`；
- `weight` 是相对比例，不存像素；窗口缩放后仍保持比例；
- 模型不持有 `Control`，因此可以纯单元测试、JSON 持久化、跨窗口复用。

## 3. 视图

`PanelLayoutView`：

- `SplitLayoutNode` → 递归 `Grid` + `GridSplitter`；
- `PanelLayoutNode` → `PanelFrame`（无标题栏；悬停显示 `×`，右键切分/浮动/清空/关闭）；
- `SplitLayoutNode` 通过 4px 透明 `GridSplitter` 命中区保持深红 1px 分隔线；
- 叶子内容由宿主实现 `IPanelComponentFactory` 创建；
- 拖动 splitter 后在下一 UI tick 取最终宽/高并写回 `LayoutChild.Weight`，窗口关闭时再显式保存；
- “浮动”把内容放入窗口内 `FloatingPanelCard`：标题条可拖动、右上角 `×` 关闭；
  卡片拖到空白 panel 中心后松开，调用 `DockFloating` 填入该 panel；
- “清空（保留空位）”把 panel 变成 `empty` 槽位，供顶部“组件”菜单/浮动卡片停靠；
- “关闭 panel”删除布局节点，单孩子 split 自动折叠；关闭最后一个 panel 显示空页提示；
- 浮动卡片关闭时明确销毁组件；停靠成功后源 panel 保持空槽。

`PageLayout.ToJson()/FromJson()` 使用 `$kind` 多态标记，保证树可逆。

## 4. 与主交易页的关系

首页默认布局（`main-trade-v3`）由 `PanelLayoutView` 递归切分：

```text
自选（窄 20%）
主区（80%）
├─ 上（72%）
│  ├─ 图表（左，宽 72%）
│  └─ 右栏（窄 28%）
│     ├─ 行情信息
│     ├─ 盘口
│     └─ 分笔成交
└─ 交易面板（下，28%，节点 id=trade-bottom）
   ├─ 持仓/委托/成交（左，宽 72%，复用交易表组件）
   └─ 三键下单（右，窄 28%）
```

`trade-bottom` 是 split 节点；空格快捷键折叠/展开整个子树，因此下单板与
持仓/委托/成交会一起收起/展开，而不是只折叠交易表。布局变化保存到
`~/.local/share/tqsdk/board/trade-page-layout.json`；右栏独立布局仍保存到
`trade-layout.json`。旧 `main-trade`/`main-trade-v2` 文件会自动迁移到 v3 默认布局。
浮动卡片在页面内部绘制，标题条与关闭按钮不依赖窗口管理器，因此在 Wayland
下位置、层级和拖放判定都可控。

## 5. 迁移步骤

1. 为 chart/watchlist/ticket/blotter 建 `IPanelComponentFactory`（已完成右栏和自定义页）；
2. 自定义页面已改为 `PageLayout` JSON（旧 Dock JSON 自动回退默认布局）；
3. 主页面、右栏与自定义页均使用自研 Engine；Dock 仅保留遗留代码路径；
4. 「新页面」动态创建顶层 TabItem，并通过 `workspaces/index.json` 重启恢复；
5. 主页面布局已持久化到 `trade-page-layout.json`，内置标签为交易/合约列表/期权。

## 7. 样式与初始布局的单一来源

初始布局、尺寸和颜色不再散落在 XAML/控件里：

- `TqSdk.Ui/UiTokens.cs` 是字体（Roboto/Inter/CJK fallback）、字号档位、
  控件/表格/工具栏高度、明暗配色、指标颜色和期权页默认值的唯一来源；
- `InitialLayouts.MainTradePage()` / `TradeRightPage()` 只引用 `UiTokens.Layout`
  和比例常量构造 `PageLayout`，首页默认权重（自选 0.20、图表 0.72、
  右栏行情 0.34/盘口 0.36/分笔 0.30、底部交易 0.72/下单 0.28）集中在此；
- XAML 通过 `StaticResource TqFont*`/`Tq*Height` 使用 token，自绘控件通过
  `AppTheme` / `UiPalette` 取色；主题切换只替换 palette，不重新写死颜色；
- 新增页面或组件时先加 token（或复用已有档位），禁止在控件内新增尺寸字面量；
  单测 `UiTokensTests` 校验字号档位有序、控件高度与表格行高关系。

## 6. 约束

- 页面可以没有 panel；关闭最后一个 panel 时显示空页面提示；
- Split 权重最小 0.01，UI 侧对 panel 设最小宽高；
- 关闭浮动卡片会销毁组件，不自动回到原 panel；
- “清空”与“关闭”语义不同：清空保留空槽供后续添加/停靠，关闭删除节点；
- 页面序列化不保存运行中的行情/交易状态，只保存组件类型和布局；
- 预构建控件（主页面自选/图表/右栏/交易面板）只允许发给初始 panel 一次；
  浮动/停靠后原 id 的空槽再次添加同类型组件必须新建控件，避免重复挂载。
