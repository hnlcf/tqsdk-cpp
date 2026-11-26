# 原生页面布局：TqSdk.Layout

> 状态：自研布局模型与 `PanelLayoutView` 已落地，交易页右侧四段已实际使用；
> 主交易页外层、交易页右栏和自定义布局页均已使用自研引擎；组件无标题栏，
> 仅保留深红色 1px 分隔线，右键组件执行切分/浮动/关闭。
> 目标抽象：页面 = 递归 Split 树；叶子 Panel = 组件；组件可浮动/关闭。

## 1. 为什么自研

Dock.Avalonia 已经能覆盖大部分需求，但它把“页面模型、视觉树、序列化、浮动窗口”
绑定在一个第三方 Dockable 模型里。项目需要：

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
- `PanelLayoutNode` → `PanelFrame`（标题、浮动、关闭、右键切分菜单）；
- 叶子内容由宿主实现 `IPanelComponentFactory` 创建；
- 右键菜单：向右切分、向下切分、浮动、关闭；
- 拖动 splitter 后把实际宽/高写回 `LayoutChild.Weight`；
- 浮动窗口关闭即销毁该组件（符合本项目当前约定）。

`PageLayout.ToJson()/FromJson()` 使用 `$kind` 多态标记，保证树可逆。

## 4. 与主交易页的关系

默认交易页的四个预构建组件（自选/图表/右栏/交易面板）由 `PanelLayoutView` 重新挂载：
保留 K 线周期条/副图菜单/历史分页/交易表状态：

```text
自选 | 图表 + 交易面板 | 右栏
                       ├─ 行情信息
                       ├─ 分笔成交
                       ├─ 盘口
                       └─ 三键下单
```

右侧四段由自研 Engine 递归切分、拖拽、浮动/关闭，并保存到
`~/.local/share/tqsdk/board/trade-layout.json`；底部交易面板仍有独立 splitter/浮动。
下一步迁移时，整个页面会替换为 `PanelLayoutView` 的等价树，组件工厂直接复用现有
`WorkspaceQuoteWidget` / `WorkspaceTapeWidget` / `WorkspaceOrderBookWidget` /
`WorkspaceOrderTicketWidget` / 图表控件。

## 5. 迁移步骤

1. 为 chart/watchlist/ticket/blotter 建 `IPanelComponentFactory`（已完成右栏和自定义页）；
2. 自定义布局页已改为 `PageLayout` JSON（旧 Dock JSON 自动回退默认布局）；
3. 主页面外层仍保留固定 Grid + 独立交易面板；下一步迁移后可移除 Dock 依赖；
4. 「新标签」可从顶部动态创建自定义页面 TabItem；动态标签列表本身的持久化仍待补；
5. 主页面布局已持久化到 `trade-page-layout.json`，固定四标签仍为静态。

## 6. 约束

- 一个页面至少保留一个 panel；关闭最后一个 panel 时显示空页面提示；
- Split 权重最小 0.01，UI 侧对 panel 设最小宽高；
- 浮动关闭后组件销毁，不自动回到原 panel；
- 页面序列化不保存运行中的行情/交易状态，只保存组件类型和布局。
