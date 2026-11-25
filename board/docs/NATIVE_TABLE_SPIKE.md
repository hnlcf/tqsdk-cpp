# 原生虚拟表格 Spike：DataGrid vs TableView

- 日期：2026-11-25
- 代码：[`board/native/spikes/TqSdk.TableSpike`](../native/spikes/TqSdk.TableSpike/)
- 环境：Fedora 44 / Wayland，.NET 10 Debug，Avalonia 12.2.0
- 目的：在自研表格前确认 Avalonia 官方控件能否满足 TQSDK Board 的持仓/委托/成交表格需求。

## 1. 结论

**不采用 `Avalonia.Controls.DataGrid` 作为新表格基础。** 官方包 readme 已明确：

> `DataGrid` is deprecated and only receives bug fixes. To display read-only
> tabular data, we recommend using `TableView`.

DataGrid 12.1.2 在功能上更全（内建排序、列重排），但它是维护模式，且我们实际只需要
只读表格 + 自己控制排序/列偏好，没必要押注一个已弃用控件。

**采用 `TableView` 作为 v1 虚拟表格基础**，外面包一层 `TqSdk.Table`：

- 固定行高 23/24/30/32px；
- 行/列回收（官方说明 TableView 基于 ListBox，recycles rows and cells）；
- 支持单选（ListBox 的 `SelectedItem` / `SelectedIndex`）；
- 支持列宽调整、列显示/隐藏、cell template、行内操作按钮；
- 不内建排序/分组/列重排 → 在 `TqSdk.Table` 里用 view model 排序 + 直接重排
  `TableView.Columns` + 持久化列宽/可见性/顺序；
- 暂不引入自研绘制表格；只有当后续出现 60 次/秒以上滚动仍必须 60fps、
  复杂分组/汇总/固定列、或 cell 内嵌图表等需求时，再升级为自绘。

## 2. 功能矩阵

| 需求 | DataGrid 12.1.2 | TableView（Avalonia 12.2 内置） | v1 结论 |
|---|---|---|---|
| 10k 行虚拟化 | 支持 | 支持（ListBox 行/单元格回收） | TableView |
| 固定行高 | `RowHeight` | 样式设置 `TableViewRow.Height` | TableView |
| 单选/选中合约 | 内建 | 继承 ListBox 选择 | TableView |
| 列宽拖动 | 内建 | `CanUserResizeColumns` | TableView |
| 列显示/隐藏 | `IsVisible` | `IsVisible` | TableView |
| 列顺序 | 内建拖动 | 需重排 Columns 集合 | 自己封装 |
| 排序 | 内建 | 无 | view model 排序 |
| 行内按钮 | TemplateColumn | CellTemplate | TableView |
| 复杂 cell 模板 | 支持 | 支持 | TableView |
| 分组/树形 | 部分/需 TreeDataGrid | 无 | 不需要或后续 |
| 维护状态 | 已弃用，仅修 bug | 当前官方推荐 | TableView |

## 3. 性能实测

窗口 1500×900，10,000 行，每行 10 列，行高 30px，持续 1,000 行更新/秒
（250 行 × 4 次/秒，每行触发 LastPrice/Profit/ProfitRatio/ProfitBrush 变更）。
`frame p95` 来自 `TopLevel.RequestAnimationFrame` 最近 240 帧。

### 空闲 + 高频更新

| 控件 | p50 | p95 | p99 | 每批 250 行更新 |
|---|---:|---:|---:|---:|
| DataGrid | 17.25ms | 17.42ms | 17.55ms | 0.01–0.04ms |
| TableView | 17.14ms | 17.38ms | 17.44ms | 0.01–0.06ms |

两者都是 60Hz 正常节奏；更新本身不是瓶颈。

### 滚动压力

TableView 用 `TableView.Scroll.Offset` 每 tick 加 30px；DataGrid 没有公开
`IScrollable`，用 `ScrollIntoView` 每次前进 1 行模拟。

| 滚动更新频率 | DataGrid p95 / p99 | TableView p95 / p99 |
|---|---:|---:|
| 10 次/秒（100ms） | 17.3 / 17.4ms | 17.4 / 17.6ms |
| 20 次/秒（50ms） | 17.4 / 17.8ms | 17.4 / 17.5ms |
| 30 次/秒（33ms） | 17.5 / 17.9ms | 17.4 / 17.7ms |
| 60 次/秒（16ms） | 31.5 / 33.1ms | 32.2 / 33.5ms |

结论：

- 常见鼠标滚轮频率（≤30 次/秒）下，两者都能保持 60fps 级别；
- 每帧都强制滚动一次时，两者都会掉到约 30fps；这不是 v1 的必须场景；
- 当前数字是 Debug 构建，不是 release/SLA；正式实现 `TqSdk.Table` 后会补
  Release p50/p95/p99、GC 和内存曲线。

## 4. TableView 使用注意

- 行高：`<Style Selector="TableViewRow"><Setter Property="Height" Value="30"/></Style>`
- 选择：`TableView.SelectedItem` / `SelectedIndex` 来自 ListBox，已验证。
- 平滑滚动：`TableView.Scroll` 是 `IScrollable` 而不是 `ScrollViewer`；
  设置 `TableView.Scroll.Offset` 即可。
- 列宽/可见性持久化：读 `TableViewColumn.ActualWidth` / `IsVisible`，恢复时
  设置 `Width` / `IsVisible`；顺序通过重排 `Columns`。
- 排序：不要期待表头点击；由 `TqSdk.Table` 的 `SortState` 对 view model 排序，
  表头 UI 自己画箭头/绑定命令。
- 行操作列：`TableViewColumn.CellTemplate` 的 DataContext 是整行 item；
  按钮点击要阻止行选择事件的副作用（按需处理）。

## 5. 复现命令

```bash
cd board/native/spikes/TqSdk.TableSpike
dotnet build
TQSDK_SPIKE_MODE=tableview \
TQSDK_SPIKE_ROWS=10000 \
TQSDK_SPIKE_UPDATES=1 \
TQSDK_SPIKE_AUTO_CLOSE_MS=10000 \
dotnet run
```

滚动压力：

```bash
TQSDK_SPIKE_MODE=tableview \
TQSDK_SPIKE_ROWS=10000 \
TQSDK_SPIKE_UPDATES=1 \
TQSDK_SPIKE_SCROLL_MS=33 \
TQSDK_SPIKE_SMOOTH_SCROLL=1 \
TQSDK_SPIKE_AUTO_CLOSE_MS=7000 \
dotnet run
```

指标写入 `/tmp/tqsdk_table_spike_metrics.json`，同时输出到 stdout。
