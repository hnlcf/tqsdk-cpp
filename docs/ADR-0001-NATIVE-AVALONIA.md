# ADR-0001：原生前端采用 Avalonia + 自绘 SkiaSharp 图表

- 状态：已接受，PoC 进行中
- 日期：2026-11-25
- 相关代码：[`board/native/`](../board/native/)
- 相关计划：[`board/docs/NATIVE_POC.md`](../board/docs/NATIVE_POC.md)

## 1. 背景

当前 TQSDK Board 由三部分组成：

1. SolidJS + TypeScript + Vite 的 Web UI；
2. TradingView Lightweight Charts v5 图表；
3. Tauri 2 桌面壳（Rust supervisor、sidecar、本地 node 和扩展宿主）。

Web/Tauri 版本已经稳定，并且是当前功能基线。但用户明确要求：

> 我的目标是纯原生的前端 UI，用 Avalonia 重写整套前端。考虑到自绘库的限制，
> 我们至少可以自己写一套绘图库，这个代价我可以承受。我的要求是原生高性能，
> 以及复刻当前基于 Web 这一套前端的功能和效果。至于指标这个问题，既然抛弃
> Web，我在考虑是不是放弃 WASM，还是我们自己用 F# 做一套 DSL。

已确认路线：先做 engine-first PoC，验证图表、虚拟表格、WS 吞吐，再决定是否
全量重写。Web/Tauri 在 PoC 期间保持稳定参考，不新增非关键功能。

## 2. 决策

### 2.1 UI 运行时

采用 **Avalonia 12.x + .NET 10**，纯原生控件，不使用 WebView 承载 Board Web。

原因：

- Linux 是当前主要运行环境，Avalonia 对 Wayland/X11 支持成熟；
- 可保留 C# 生态、async、System.Text.Json、HTTP/WebSocket 和跨平台打包；
- 与现有 node REST/WS 协议天然解耦，不需要把数据层搬进浏览器；
- 可对图表、虚拟表格等性能敏感区域做完全自绘。

### 2.2 图表

自研分层绘图库：

```text
TqSdk.Chart.Core      纯模型、坐标、布局、刻度、命中测试，无 UI 依赖
TqSdk.Chart.Skia      SkiaSharp 渲染，只接收不可变场景/视口/十字光标
TqSdk.Chart.Avalonia  Avalonia 控件 + ICustomDrawOperation + 输入
```

图表渲染必须：

- 直接拿 `SKCanvas` 绘制，**不能**每帧用高层 `DrawingContext` 逐根 K 线；
- 只遍历可见区间；总数据 20k/100k 不应导致线性重绘；
- 静态图层（背景/网格/标题/时间轴）缓存为 `SKPicture`，动态层只画蜡烛/指标线、十字光标、最新价和选中态；
- 网络线程不直接触发控件绘制；UI 线程按帧/定时器合并更新。

### 2.3 指标

- 内置指标先编译进主程序，计划用 F# 实现为强类型序列库；
- 内置指标不经过 WASM，不走 JS 解释器；
- F# DSL 只编译到受限 IR（`lag`、`rolling`、`ema`、`sma`、`highest`、
  `lowest`、`cross`、`shift` 等序列代数），不在 UI 线程执行任意脚本；
- 只有第三方插件生态确有必要时，才用 Wasmtime .NET 继续承载 TQW1 WASM；
- 策略插件与指标插件分开设计，不共享不受限的脚本执行模型。

### 2.4 主题与表格

- 客户端颜色必须集中管理：UI 色值只在 `AppTheme`，XAML 使用共享
  `SolidColorBrush` 资源（`Tq...`），主题切换原地改 Color，不重建窗口；
- 图表实际调色板由 `AppTheme.Chart` 提供，`Chart.Core` 的 Dark/Light 仅作为
  图表库默认值；涨K为空心红，跌K/成交量暗色 `#00F1F1`、亮色 `#009E9E`；
- 自定义表格采用 `TqSdk.Table` 封装 Avalonia `TableView`，排序/列宽/显隐/
  排序列持久化，主题通过 `TableTheme` 注入；
- Desktop 源码中的散落色值由单测扫描守门。

### 2.5 服务端与桌面壳

- node 仍是唯一数据/交易服务端，原生 UI 直接访问 REST + WS；
- Tauri 的 supervisor/sidecar/token/窗口扩展能力后续在 C# 重做，或把必要的
  Rust supervisor 作为独立进程保留；
- 不把 node 逻辑复制进 UI 进程，避免两套交易状态机。

## 3. 备选方案

| 方案 | 结论 |
|---|---|
| 继续 Web/Tauri | 功能最稳，但达不到用户要求的纯原生、统一渲染和高帧率目标 |
| Qt/C++ 重写 | 性能好，但 UI 开发效率、C# 数据层复用和长期维护成本不如 Avalonia |
| Avalonia + 第三方图表库 | 受库的 pane/指标/交互扩展限制，难以复刻现有图表细节，故自研核心 |
| Avalonia + WebView 嵌 Board Web | 不是纯原生，无法解决性能和双运行时问题 |
| 指标继续 WASM | 保留插件兼容性，但内置指标走 WASM 增加启动、调试和 AOT 成本；作为插件方案保留 |

## 4. 后果

### 正面

- 图表、表格、指标可以共享一套原生数据/渲染模型；
- 没有浏览器 DOM、CSS、WebView 和 JS GC 的不可控开销；
- 可以精确控制 pane 布局、十字光标、持仓线、选中态和虚拟滚动；
- 后续可做 AOT/trimming、单文件发布和原生安装包。

### 负面 / 风险

- **不能远程浏览器访问**：纯原生窗口替代不了 Web URL；
- **无法像素级复刻 Web CSS**：目标改为功能/交互/信息密度等价，而非逐像素；
- Tauri 的 supervisor、sidecar、token、扩展宿主需要重做；
- 短期存在 Web 与原生双实现，修 bug 可能要做两次；
- Avalonia 与 SkiaSharp 版本必须成对验证，原生资产问题会直接导致启动崩溃；
- .NET 10.0.13 分层 JIT 在高压 resize 场景存在 `libclrjit` 崩溃；Desktop 已关闭
  TieredCompilation/PGO 作为 workaround，升级 runtime 后必须复核；
- F# 指标库/DSL 的设计和工具链仍是新增成本。

## 5. 通过标准（摘要）

完整标准见 [`board/docs/NATIVE_POC.md`](../board/docs/NATIVE_POC.md)：

- 20,000 根 K 线、4 pane，稳态 p95 < 16ms；
- 1,000 quote diffs/s 时 UI 线程不阻塞，价格/持仓更新可合并；
- 10,000 行虚拟表格滚动 60fps，排序/筛选不丢状态；
- 持仓、委托、成交、下单闭环可对着真实 node 跑通；
- 连续运行 2 小时内存稳定，无持续增长。

在通过标准达成前，**不删除 Web/Tauri 线，不把原生 UI 作为默认发行版**。

## 6. 当前 PoC 证据

- Avalonia 窗口在 Fedora 44 / Wayland 启动成功；
- 真实 node 600 根 1m K 线 + WS 实时 quote；
- 4 pane：K 线、成交量、EMA20/60、RSI14；
- 1,600×900 下 2,000 根可见 K 线稳态渲染约 5ms（Debug 构建）；
- 十字光标、滚轮缩放、左键拖动、实时最后一根 K 线更新已跑通；
- 98 个 .NET 单元/渲染测试通过；100k 稀疏 quote 合并约 37.9ms；
  28,486 合约目录刷新+索引约 2.2s，`lwg2701` 查询约 9ms；
- 深/浅双主题、空心涨K、青色跌K/成交量、交易表排序/列偏好与工作区布局恢复已跑通；
  16 轮下单+resize+主题切换压测无崩溃，UI 帧 p95 约 17.5ms。

## 7. 待决问题

1. F# 指标库是否与 `TqSdk.Chart.Core` 同解决方案，还是独立 `TqSdk.Indicators`？
2. F# DSL 的语法/IR 边界和错误诊断格式；
3. 表格列顺序拖拽、导出和超大数据集仍需继续验证；
4. Tauri supervisor 是 C# 重写还是保留 Rust 子进程；
5. 原生发行版的自动更新、崩溃上报和打包格式（deb/rpm/AppImage）。
