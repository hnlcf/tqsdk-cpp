# 原生插件系统设计（提案）

- 状态：Proposed，尚未实现
- 日期：2026-11-27
- 适用：`board/native` 原生 Avalonia 客户端
- 相关：[WASM 扩展系统](EXTENSIONS.md)、[指标 ABI](INDICATORS.md)、
  [原生架构](NATIVE_ARCHITECTURE.md)、[ADR-0001](../../docs/ADR-0001-NATIVE-AVALONIA.md)

## 1. 目标

### 1.1 v1 目标

- 支持第三方 **指标插件**：用户安装后不出应用即可在原生图表上显示。
- 复用 Web 已有的 TQW1 指标 ABI、manifest schema 2 和 Rust SDK，尽量做到
  **同一份 `.wasm` 同时服务 Web 和原生端**。
- 插件只能计算数值，不能访问文件、网络、UI、交易接口。
- 插件计算不阻塞 UI 线程；单个插件失败、超时或崩溃不能拖垮主程序。
- 与 NativeAOT 发布兼容。
- 内置指标继续使用编译进程序的 F# 实现，不因插件系统引入启动开销。

### 1.2 非目标（v1）

- 不允许加载任意 `.dll` / `.so` / `.dylib` 作为第三方插件。
- 不允许插件直接创建 Avalonia 控件、窗口或任意绘制像素。
- 不做插件市场、自动下载、远程更新和支付；先支持本地安装目录。
- 暂不把策略插件接入实盘交易；TQW2 留到指标链路稳定后。
- 暂不做任意 UI 面板插件；如需要，先用声明式 manifest 扩展。

## 2. 关键约束

### 2.1 NativeAOT

原生客户端使用 `PublishAot=true`。NativeAOT 没有 JIT，不能安全地动态加载
任意托管程序集；即使关闭 AOT，跨版本托管插件也会把异常、GC 和依赖冲突带进
主进程。因此第三方插件不能走“C#/.NET DLL 插件”路线。

### 2.2 安全边界

插件是不可信代码。无论用哪种运行时，都必须满足：

- 不能读写文件、环境变量、网络；
- 不能调用交易/下单 API；
- 不能无限分配内存或无限循环；
- 不能通过 manifest 路径穿越读取任意文件；
- 计算错误只能影响该插件，不影响图表和其他插件。

### 2.3 性能目标

- 指标请求异步执行，UI 线程只接收结果并更新不可变 scene；
- 20,000 bars 的 TQW1 计算不应造成可见卡顿；
- 同一标的/周期/参数组合的结果应缓存；
- bar 追加时优先做增量或短窗口重算，禁止每 tick 全量重算。

## 3. 方案对比

| 方案 | NativeAOT | 安全隔离 | 复用 Web 插件 | 复杂度 | 结论 |
|---|---|---|---|---|---|
| 托管 `.dll` 插件 | 不支持/不可靠 | 无 | 否 | 中 | 否决 |
| 原生 `.so` C ABI 插件 | 可行 | 无，崩溃即主进程崩溃 | 否 | 高（ABI/平台） | 只允许内部受信模块，不让第三方使用 |
| 主进程内嵌 Wasmtime | 可行但原生库依赖重 | 中（同一进程） | 是 | 中高 | 备选，不作为第一版 |
| Rust WASM sidecar | 完全兼容 | 强（进程 + WASM 双重） | 是 | 中 | **推荐** |
| F# 脚本/DSL 主进程执行 | 可行（解释 IR） | 取决于 IR 白名单 | 否 | 中 | 用于内置/用户公式，不作为第三方任意代码运行时 |
| .NET JIT sidecar + F# 脚本 | 主进程兼容 | 中（独立进程） | 否 | 高（第二运行时） | 不建议作为 v1 |

### 3.1 推荐组合

1. **第三方插件：Rust `tqsdk-plugin-host` sidecar + WebAssembly/TQW1。**
   - 直接复用 `board/extensions/host/crates/tqsdk-wasm-host` 的 manifest、
     wasmtime、fuel/epoch、签名校验和 TQW1 编解码。
   - 插件崩溃只影响 sidecar，supervisor 重启；主程序仍可继续交易和画图。
   - Web 和原生共用插件包，减少双实现。

2. **内置指标：继续使用 `TqSdk.Indicators`（F# 编译进程序）。**
   - 启动快、调试直接、无 IPC 开销。
   - 与第三方插件在 UI 中统一显示为“指标”，但注册来源不同。

3. **F# DSL：作为“公式指标”层，不替代第三方插件沙箱。**
   - 解析为受限表达式 IR，在 C#/F# 内解释执行；
   - 只允许白名单算子（SMA/EMA/rolling/highest/lowest/shift/cross 等）；
   - 不生成/加载程序集，不访问 IO。
   - 适合内置指标作者和高级用户写简单公式；不作为不可信插件运行时。

## 4. 总体架构

```text
Avalonia Desktop
  ├─ PluginRegistry
  │    ├─ bundled manifests (只读)
  │    └─ user manifests (可安装/删除)
  ├─ IndicatorManager
  │    ├─ built-in F# indicators
  │    └─ PluginIndicatorProvider
  │          ├─ result cache (symbol|period|plugin|params|barVersion)
  │          └─ PluginHostClient
  │                │  TPH1 framed IPC (UDS / named pipe)
  │                ▼
  │          tqsdk-plugin-host (Rust)
  │                ├─ manifest/signature/path 校验
  │                ├─ wasmtime Engine
  │                ├─ TQW1 indicator
  │                └─ TQW2 strategy（后续）
  │
  └─ ChartScene ← ChartSeries（主线程应用结果）
```

### 4.1 新增项目/模块

| 模块 | 语言 | 职责 |
|---|---|---|
| `TqSdk.Plugins` | C# | manifest 模型、注册表、插件描述、结果缓存、错误状态；不引用 Avalonia |
| `TqSdk.PluginHost.Client` | C# | TPH1 帧协议、连接/重连、请求超时、取消 |
| `tqsdk-plugin-host` | Rust | wasmtime 沙箱、TQW1/TQW2、插件目录、签名校验 |
| `TqSdk.Desktop` | C# | 插件列表 UI、指标开关、把输出映射为 ChartSeries |
| `TqSdk.Indicators` | F# | 内置指标与 F# DSL/IR 实现（DSL 可另拆） |

边界规则：

- `TqSdk.Plugins` 不引用 Avalonia、SkiaSharp、网络和交易层；
- `TqSdk.PluginHost.Client` 不引用 UI；
- `TqSdk.Desktop` 负责把插件结果转成 `ChartSeries`，不得让插件结果直接操作控件；
- 插件 host 是独立进程，不共享主程序的日志/配置/交易对象。

## 5. 插件包与目录

### 5.1 目录

```text
<app-data>/tqsdk/plugins/
  <id>@<version>/
    manifest.json
    plugin.wasm
    signature.ed25519   # 可选
```

内置插件位于安装包的只读资源目录，例如：

```text
<install>/plugins/
  ema6/{manifest.json, ema6.wasm, sha256.txt}
```

### 5.2 包格式

v1 支持两种安装方式：

- 解压目录：便于开发和本地测试；
- `.tqplugin`（zip）：包含 manifest、wasm、可选签名，安装时解压到 staging 后
  原子 rename。

安装校验顺序：

1. manifest JSON schema、id/version/kind/abi；
2. entry 路径必须是包内相对路径，禁止 `..` 和绝对路径；
3. `.wasm` 的 SHA-256；
4. 有签名时用 Ed25519 验证；
5. 拒绝任何 WASM import；
6. 写入 staging，`fsync` 后原子移动到 `<id>@<version>`。

### 5.3 兼容性

- 复用现有 manifest schema 2 和 TQW1 ABI v1；
- Web 的 `schema:1` 旧 manifest 继续读取并归一化为 `entry`；
- 原生 host 的 IPC 协议单独版本化为 `TPH1`；
- 插件 ABI 不兼容时在 UI 中标记“不支持”，不加载、不影响其他插件。

## 6. Host 进程与 TPH1 IPC

### 6.1 进程模型

- 主程序启动时按需启动一个 `tqsdk-plugin-host`，而不是每个插件一个进程；
- host 内部每个插件一个 wasmtime `Module`，按请求串行或小并发执行；
- host 崩溃/退出时 supervisor 自动重启，主程序把相关插件标记为“暂时不可用”；
- 插件目录、日志路径、socket 路径通过命令行/环境变量传入；
- 第一版 Linux 使用 Unix domain socket；Windows/macOS 后续用 named pipe。

可以复用 `TqSdk.Supervisor.ChildProcessSupervisor` 的启动/重启/日志能力；
host 的 ready 使用一次 `hello` 握手，不依赖 HTTP 健康检查。

### 6.2 帧格式

每条消息：

```text
u32 magic      = "TPH1"
u16 version    = 1
u16 kind       = REQUEST | RESPONSE | EVENT
u32 request_id
u32 header_len
u8  header[header_len]   // UTF-8 JSON
u32 payload_len
u8  payload[payload_len] // 二进制 f64 / bytes
```

- JSON 头只放小型元数据（op、plugin_id、bars、params、error code）；
- OHLCV、参数、输出数组放二进制 payload，避免 20k bars 的 JSON 膨胀；
- 所有整数小端序；
- 单帧最大 `8 MiB`，超限直接断开；
- request_id 支持乱序响应，v1 客户端对每个插件最多一个在途请求。

### 6.3 操作

```text
hello                 host 版本、支持 ABI、插件根目录
list                 扫描/校验插件目录，返回 descriptor
load                 加载 module（校验 hash/签名/imports）
unload               释放 module
compute_indicator    TQW1 bars + params -> output channels
strategy_event       TQW2（后续）
shutdown
```

错误码至少包括：`BAD_MANIFEST`、`UNSUPPORTED_ABI`、`INTEGRITY`、
`IMPORT_NOT_ALLOWED`、`LIMIT`、`TIMEOUT`、`CRASH`、`INTERNAL`。

### 6.4 生命周期

```text
Desktop start
  → PluginRegistry 扫描 manifest（不执行 wasm）
  → 用户启用插件/打开指标设置
  → 懒启动 plugin-host
  → hello → list → load(plugin)
  → compute_indicator（每次图表数据变化）
  → 结果写 cache → UI 线程读 cache → ChartScene
  → 应用退出：shutdown → host exit
```

### 6.5 超时和取消

- 每次 compute 默认 `epoch_ms=500`、`fuel=50_000_000`；
- 客户端请求超时 `1s`；超时后取消该请求并把插件标记为 degraded；
- 新请求覆盖旧请求时，旧请求结果必须带 bar version，过期结果丢弃；
- host 重启后客户端重新 `hello/list/load`，不阻塞 UI。

## 7. 指标接入原生图表

### 7.1 数据与缓存

请求键：

```text
symbol | period | plugin_id | plugin_version | params_hash | first_bar_time | last_bar_time
```

- 全量 20k bars 只在首次/切周期/参数变化时计算；
- 实时最后一根 bar 变化时，优先只传最近窗口（例如最近 512 根）；
- 输出与输入等长；`NaN` 表示不绘制；
- 结果不可变，UI 线程只做 `ChartScene` 构建，不等待 IPC。

### 7.2 输出映射

manifest 的输出类型映射到现有图表能力：

| manifest plot | 原生渲染 |
|---|---|
| `line` | `ChartSeriesKind.Line` |
| `histogram` | `ChartSeriesKind.Histogram` |
| `band` | 两条 line，主图/副图共用 pane |
| `area` | 第一版可降级为 line + fill，或暂不支持 |
| `markers` | 第一版暂不支持，后续加 marker overlay |

pane：

- `main`：叠加主图；
- 其他 pane id：与现有 RSI/MACD 一样创建 `ChartPaneKind.Sub`；
- 插件输出不得动态增加无限 pane；每个插件最多 2 个副图；
- 颜色优先 `colorDark/colorLight`，没有则使用 host 分配的固定调色板，
  避免亮色主题下低对比度。

### 7.3 失败隔离

- 单个插件 load/compute 失败：图表继续显示其他指标，状态栏给出插件名和错误码；
- host 不可用：插件指标隐藏并标记“host 离线”，内置指标不受影响；
- 输出长度、NaN/Inf 数量、pane 数量超限：拒绝该次结果，不修改现有 scene；
- 同一插件连续失败 3 次自动禁用，可在插件设置中手动重试。

## 8. F# DSL / 公式指标

### 8.1 定位

F# DSL 不运行任意第三方代码，而是提供一个**受限公式编译器**：

```text
ema(close, 20)
sma(close, 60) > sma(close, 120)
highest(high, 20) - lowest(low, 20)
cross_above(fast, slow)
```

### 8.2 执行模型

- 解析为 AST；
- 类型检查（序列/标量/布尔）；
- 编译为受限 IR（`Lag`、`Rolling`、`Ema`、`Sma`、`Highest`、`Lowest`、
  `Shift`、`Cross`、`Add`、`Sub`、`Mul`、`Div`、`Compare`）；
- 由原生解释器在 bar 数组上执行；
- 不生成程序集、不 `Assembly.Load`、不访问 IO；
- 限制：表达式深度、节点数、窗口上限、输出数量、执行时间。

### 8.3 与 WASM 插件的区别

- F# DSL 面向“可信公式”，默认只在本地编辑，不参与插件市场；
- WASM 面向“不可信第三方”，必须走 sidecar 沙箱；
- 两者共用 `IndicatorManager` 和 `ChartSeries` 输出模型，但运行时完全分离。

## 9. 策略插件（后续）

策略使用现有 TQW2 事件/动作 ABI：

```text
INIT/BAR/TICK/ORDER_UPDATE/TIMER/SHUTDOWN
  → plugin actions
  → 宿主风控/权限/账户校验
  → node order task / 撤单接口
```

硬性规则：

- 插件不能直接持有交易客户端；
- 所有 `PLACE_ORDER`/`CANCEL_ORDER` 由主程序转换为现有交易请求；
- 必须经过预检、风控、账户权限和审计；
- 策略插件默认不自动启动，需要用户显式授权；
- v1 不接实盘，只在 sim/回放环境验证。

## 10. 声明式 UI 插件边界

v1 不支持任意 Avalonia 控件插件。后续若需要扩展面板：

- manifest 只声明组件类型和数据源；
- 宿主提供有限组件集（曲线、表格、标签、按钮）；
- 插件不能直接拿到 `Window`/`Control`/`Dispatcher`；
- 任何布局变更仍由原生 `PanelLayoutView` 管理。

这样可以避免 AOT 动态 UI 加载、XAML 注入和布局系统被插件破坏。

## 11. 安全模型

| 风险 | 控制 |
|---|---|
| 恶意 wasm 读文件/网络 | 无 import；host 不提供 WASI/文件/网络接口 |
| 无限循环 | fuel + epoch 超时 |
| 内存爆炸 | wasmtime 内存上限 + 输出容量校验 |
| 路径穿越 | manifest 只允许包内相对路径 |
| 供应链篡改 | SHA-256 + Ed25519；trust store |
| 插件崩溃拖垮 UI | 独立 host 进程 + supervisor 重启 |
| 插件输出污染 UI | 只接受长度/范围校验后的 f64 通道；不执行插件绘制代码 |
| 交易越权 | 策略动作必须在主程序经过预检/风控/审计 |

信任等级：

```text
bundled      随安装包发布，默认启用
verified     有受信发布者签名，安装时提示权限
unsigned     用户手动安装，默认禁用，需显式启用并显示警告
```

## 12. 打包与跨平台

- `tqsdk-plugin-host` 作为独立可执行文件随安装包发布；
- Linux x64 首先支持；Windows/macOS 在 host 的 wasmtime 依赖验证后补齐；
- host 缺失或平台不支持时，第三方插件功能禁用，内置 F# 指标和交易功能不受影响；
- 插件目录不放进主程序集，避免 AOT 链接和升级耦合；
- 第一方 WASM 插件可由现有
  `scripts/build_wasm_plugins.sh` 生成并复制到安装包；
- 原生安装包需要同时包含 host 二进制和内置插件目录。

## 13. 分阶段落地

### Phase 0：契约与只读注册表

- 新增 `TqSdk.Plugins`：manifest/descriptor/registry、路径校验、错误模型；
- 扫描内置/用户插件目录，设置页显示插件列表和兼容状态；
- 单元测试：manifest、路径穿越、ABI/版本拒绝、损坏文件回退。

### Phase 1：TQW1 指标 host

- 新增 Rust `tqsdk-plugin-host`（复用 `tqsdk-wasm-host`）；
- 实现 `hello/list/load/compute_indicator`；
- 原生 `PluginHostClient` + `PluginIndicatorProvider`；
- 用 `ema6.wasm` 在原生图表显示至少 1 个主图指标；
- 超时/崩溃/输出长度校验/缓存测试。

### Phase 2：安装与策略

- `.tqplugin` 解压安装、SHA-256/Ed25519、staging 原子安装；
- 插件设置 UI：启用/禁用、参数、颜色、卸载、错误详情；
- 策略 TQW2 事件循环，仅 sim/回放。

### Phase 3：F# DSL

- AST/IR/解释器、白名单算子、错误诊断；
- 公式编辑器、保存到指标配置；
- 与 WASM 插件共用 UI 注册和输出适配。

### v1 通过标准

- 安装一个第三方 TQW1 插件，图表显示正确曲线；
- 20k bars 计算不阻塞 UI，结果可缓存；
- 恶意 wasm（import/死循环/超大内存/坏输出）被拒绝且主程序不崩溃；
- host 被杀后自动重启，内置指标和交易不受影响；
- AOT 安装包在 Linux x64 启动并加载内置 WASM 插件；
- Web 与原生对同一 manifest/params 输出数值一致（容差测试）。

## 14. 待确认决策

1. **第三方插件范围**：v1 是否只做指标，策略 TQW2 延后？
2. **F# DSL 定位**：只做内置/可信公式，还是希望用户也能编写并保存公式？
3. **Host 形态**：是否接受独立 Rust sidecar（推荐），还是坚持主进程内嵌
   wasmtime？
4. **插件 UI**：未来是否需要自定义面板？如果需要，是否接受只做声明式组件？
5. **分发**：第一版只支持本地目录/文件安装，还是必须做在线插件市场？

在以上决策确认前，不建议直接实现插件执行链路；先把 Phase 0 的 manifest/
registry 契约做出来，风险最低。
