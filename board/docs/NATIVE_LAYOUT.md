# 原生页面布局：TqSdk.Layout

> 状态：自研布局模型与 `PanelLayoutView` 已落地，交易页右侧四段已实际使用；
> 主交易页外层仍保留固定 Grid（图表/底部交易面板），自定义页面仍暂用 Dock。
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

当前默认交易页外层暂时保留固定 Grid；右侧四段已经由 `PanelLayoutView` 托管，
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

1. 为 chart/watchlist/ticket/blotter 建 `IPanelComponentFactory`；
2. 默认交易页加载一个内置 `PageLayout`；
3. `Space` 映射为交易面板 `Collapsed` 切换；
4. 把 `WorkspacePageStore` 从 Dock JSON 迁移为 `PageLayout` JSON；
5. 保留 Dock 作为临时兼容层，确认迁移稳定后移除。

## 6. 约束

- 一个页面至少保留一个 panel；关闭最后一个 panel 时显示空页面提示；
- Split 权重最小 0.01，UI 侧对 panel 设最小宽高；
- 浮动关闭后组件销毁，不自动回到原 panel；
- 页面序列化不保存运行中的行情/交易状态，只保存组件类型和布局。
