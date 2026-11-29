# 原生 Board PoC 计划与通过标准

> 关联决策：[ADR-0001](../../docs/ADR-0001-NATIVE-AVALONIA.md)
> 关联代码：[board/native/README.md](../native/README.md)
> 状态：阶段 1–4 已通过（sim 交易闭环）；真实账户验收与生产替换仍按阶段 5 条件推进。
> 更新：2026-11-29，原生解决方案现为 250 项常规测试门禁。

## 1. 目的

在投入完整 Avalonia 重写之前，用一个小而真实的垂直切片回答四个问题：

1. **图表**：完全自绘的 K 线/指标/多 pane 能否达到原生交互帧率？
2. **行情**：node WS 的高频字段级 diff 能否在不阻塞 UI 的情况下合并？
3. **表格**：10,000 行持仓/委托/成交的虚拟滚动能否稳定 60fps？
4. **交易闭环**：原生 UI 能否对着真实 node 完成下单、撤单、持仓/成交刷新？

只有这四个问题都通过，才进入全量重写；否则保留 Web/Tauri 作为主前端。

## 2. 非目标

- PoC 不要求像素级复刻 Web CSS；
- 不要求一次覆盖期权链、策略、回测、插件市场全部功能；
- 不要求 remote browser（纯原生没有浏览器 URL 访问）；
- 不要求先做 F# DSL；内置指标先编译进主程序。

## 3. 阶段与交付物

### 阶段 1：图表 engine（已完成）

交付：

- `TqSdk.Chart.Core`：bar、viewport、layout、price scale、nice ticks、命中测试；
- `TqSdk.Chart.Skia`：K 线、成交量、线系列、价格轴、时间轴、十字光标；
- `TqSdk.Chart.Avalonia`：`TqChartControl`，鼠标 pan/zoom/crosshair；
- 真实 node REST K 线 + WS quote 最后一根 K 线更新；
- headless render 测试和 20k/2k 可见 bar 基准。

验收结果：

- [x] Fedora/Wayland 原生窗口启动；
- [x] 4 pane 同时绘制；
- [x] 2,000 根可见 K 线稳态 < 16ms（Debug 实测约 5ms）；
- [x] 真实 node K 线 + WS 状态 + 实价更新；
- [x] 阶段 1 时 17 个 .NET 测试通过；当前全解决方案 250 项常规测试通过。

### 阶段 2：行情吞吐（部分完成）

已交付：

- WS `/stream` 连接、welcome 后订阅、20s ping、指数退避重连；
- sparse quote diff 逐字段合并，null 保留旧值；
- 后台线程只写 `QuoteBook`，UI 250ms 采样，不逐 tick 触发绘制。

仍需做：

- [x] 1,000 diffs/s 合成回放，记录 UI 帧时间和 GC（B1/B2：999.5/s，2h p95 4.35ms，RSS +4.04%）；
- [ ] 多合约 + 多 topic（account/position/order/trade）合并；
- [ ] msgpack 支持与 JSON 路径的等价测试；
- [ ] 断线重连后的状态收敛/缺口检测。

### 阶段 3：虚拟表格（完成）

Spike 结论见 [NATIVE_TABLE_SPIKE.md](NATIVE_TABLE_SPIKE.md)：DataGrid 已弃用，
v1 采用 Avalonia 内置 `TableView` + `TqSdk.Table` 封装，不立即自研。

目标：

- 10,000 行持仓/委托/成交混合表；
- 固定行高（标准 30/32px，紧凑 23/24px）与稳定 DOM/节点复用；
- 排序、筛选、列宽、列显示持久化；
- 行内操作按钮（平仓/撤单）不因滚动丢失；
- 滚动时 p95 帧 < 16ms，快速拖拽不白屏。

已实现：

- `TqSdk.Table` 封装虚拟化 `TableView`，`TableSortState` + `TableLayoutStore` 纯单测覆盖；
- 列宽/显隐/排序列原子持久化到工作区 `tables.json`；
- 交易表接入持仓/委托/成交，行内反手/平/移、双击打开 K 线、右键撤单/复制；
- 主题通过 `TableTheme` 注入，与 AppTheme 共享刷子。

### 阶段 4：交易闭环（sim 已完成，真实账户待验收）

需要一个真实 node（sim 或 SimNow）：

- 合约搜索/自选；
- 持仓、委托、成交、账户；
- 下单（限价/市价）、撤单、平仓；
- WS 增量与 REST 快照对账；
- 错误/拒绝/断线状态可见；
- 表格与下单板在同一原生窗口内不互相阻塞。

### 阶段 5：Go / No-Go

Go 条件（全部满足）：

- 阶段 1–4 的通过标准全绿；
- 双实现维护成本可接受（Web 只做关键修复）；
- F# 指标库/DSL 的可行性验证完成；
- 打包/升级/崩溃恢复方案明确。

No-Go 或延期条件：

- 表格滚动或高频行情无法稳定；
- 原生 UI 功能差距持续扩大；
- Tauri supervisor/扩展宿主重做成本超出预算；
- 用户仍需要浏览器远程访问。

## 4. 性能通过标准

| 项目 | 目标 | 当前状态 |
|---|---|---|
| 20,000 根总数据、4 pane | 稳态 p95 < 16ms | 阶段 1 通过（Debug 约 5ms / 2k 可见） |
| 2,000 根可见 K 线 | 稳态 < 16ms | 通过（Debug 约 5ms） |
| 1,000 quote diffs/s | UI 线程不阻塞、无持续队列增长 | B1/B2 通过：2h 999.5/s，p95 4.35ms |
| 10,000 行虚拟表格 | 滚动 60fps | Spike 与 NativeAOT 数据层基准通过（B5）；真实 GPU 滚动沿用 Spike 数据 |
| 连续 2 小时 | 内存稳定，无持续增长 | B2 通过：RSS +4.04%，句柄 +0 |
| 断线恢复 | 30s 内状态收敛 | IPC/WS 重连路径有单测；真实柜台 7 天 soak 仍待环境 |

注意：当前数字是 Fedora 44 / Wayland / Debug 构建 / 单机；不能当作 release
或跨机器承诺。正式基准需要：

- Release + runtimeconfig（当前为规避 .NET 10 JIT 崩溃关闭 TieredCompilation/PGO）；
- 固定 CPU 频率/负载说明；
- 100 帧以上 warmup，报告 p50/p95/p99；
- 同时记录 managed heap、working set、GC gen0/1/2；
- 图表基准与表格基准分开，避免互相干扰。

## 5. 当前证据

- 真实 node `http://127.0.0.1:18091`：600 根 1m K 线，WS online，
  `SHFE.rb2701` 实时价 3062.0（+1.56%），4 pane，渲染 1.62–3.29ms；
- headless 20k/180 可见：首帧约 32ms，稳态 0.9–3.3ms；
- headless 20k/2000 可见：首帧约 36ms，稳态约 5.0ms；
- Skia 版本必须与 Avalonia 对齐：Avalonia 12.2.0 → SkiaSharp 3.119.4；
- 测试：全解决方案 250 项常规门禁（另有 3 项性能用例单独 advisory）；
- B3 图表 DPR 1.0/1.25/1.5/2.0、B4 SKPicture 静态层、B5 NativeAOT 10k 行基准
  见 [NATIVE_PERF.md](NATIVE_PERF.md)；
- 多账户/结算单/银期转账实现与验收边界见 [../../docs/MULTI_ACCOUNT_CLIENT.md](../../docs/MULTI_ACCOUNT_CLIENT.md)。

## 6. 风险与缓解

| 风险 | 缓解 |
|---|---|
| SkiaSharp/Avalonia 原生资产不匹配 | 版本锁定 + 启动冒烟测试 + Linux 原生资产包 |
| 自绘图表交互回归 | Core headless 单测 + Skia 截图测试 + 真实 UI 冒烟 |
| 网络线程碰 UI | 只允许 `QuoteBook`/队列跨线程，控件更新走 UI 线程采样 |
| 双实现维护 | PoC 期间 Web 只接收关键修复；先冻结新功能 |
| F# DSL 过度设计 | 先做内置指标序列库，DSL 只覆盖已证明需要的算子 |
| 纯原生失去浏览器访问 | 保留 Web 作为独立部署形态，或后续做远程渲染/导出方案 |
