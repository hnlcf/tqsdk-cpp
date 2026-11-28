# 原生插件系统设计（v2 方向）

- 状态：Phase 0/1 已实现，Phase 2 部分实现；仍在扩展
- 日期：2026-11-27
- 适用：`board/native` 原生 Avalonia 客户端
- 相关：[原生架构](NATIVE_ARCHITECTURE.md)、[ADR-0001](../../docs/ADR-0001-NATIVE-AVALONIA.md)、
  [Web WASM 扩展](EXTENSIONS.md)（仅作历史参考）

## 实现快照

- 已实现：Contracts、TIP1 帧/二进制、UDS + Windows 命名管道、独立 IndicatorHost、
  6 个内置 F# 插件、Desktop 异步指标缓存、FCS 源码编译缓存、源码导入 UI、
  逐指标设置窗口、动态参数编辑、输出样式（线型/粗细/颜色）、参数持久化/卸载、
  NativeAOT 客户端 + 自包含 host/compiler 打包。
- 已实现：内置指标与用户插件走同一 `IIndicatorPlugin`，Desktop 不再引用指标数学库。
- 已实现：C# 预编译指标 DLL + 清单的安装路径，示例/模板解决方案
  `board/native/samples/indicators-csharp/TqSdk.Indicator.CSharp.Template.slnx`
  （含 contracts 工程），由集成测试端到端验证。
- 待实现：签名/信任 UI、每插件进程隔离、策略 UI、NuGet 依赖。多文件源码和独立 StrategyHost 骨架已支持。
- 模板：`board/native/samples/indicators/IndicatorTemplate.fs`（通用模板）和
  `MultiEma.fs`（6 条 EMA 示例），使用说明见同目录 `README.md`。
- 契约与语言策略：[ADR-0002](../../docs/ADR-0002-PLUGIN-CONTRACTS.md)；
  策略插件指南：[STRATEGY_PLUGINS.md](STRATEGY_PLUGINS.md)。

## 0. 2026-11-27 方向变更

本客户端不再采用 Rust/WASM sidecar，改为：

1. 指标/策略实现使用 **.NET + F#**；
2. 指标实现放在**独立 .NET 进程**，与 Avalonia 客户端通过 IPC 通信；
3. F# DSL 暂不考虑；插件是编译好的 F# 实现，不是脚本语言；
4. 先完成指标插件框架、流程和接口边界，再只做策略框架；
5. 内置指标与第三方指标**不区分**，全部通过新插件接口重新实现；
6. 运行时只加载预编译 DLL；用户导入源码时由客户端使用
   **FSharp.Compiler.Service 编译 + 缓存**，不需要用户手动编译。

因此本文替换此前“复用 Web TQW1/WASM + Rust wasmtime”的原生方案。
Web 端现有 WASM 扩展体系保持不动，但原生日后不加载 `.wasm`。

## 1. 范围

### 1.1 v1 目标

- 定义稳定的 F# 指标插件契约；
- 启动独立的 `TqSdk.IndicatorHost` 进程；
- 内置指标（EMA/BOLL/MACD/RSI/ATR 等）与第三方指标使用同一套接口、加载流程和 UI；
- 客户端只负责取数、缓存、调度、把输出转成 `ChartSeries`；
- 插件计算不阻塞 UI 线程；host 崩溃可恢复；
- 与 NativeAOT 客户端兼容；
- 完成接口边界后再复制到策略框架，不在指标阶段混入下单逻辑。

### 1.2 非目标（当前阶段）

- 不做 F# DSL、公式编辑器或运行时脚本编译；
- 不加载 WASM；
- 不允许插件直接创建 Avalonia 控件或窗口；
- 不做插件市场、在线下载和自动更新；
- 暂不实现策略插件；只预留独立 `StrategyHost` 的位置；
- 暂不承诺对不可信第三方代码的强安全沙箱（见第 7 节，需要确认）。

## 2. 关键约束

### 2.1 NativeAOT 客户端

客户端继续使用 NativeAOT。客户端可以引用**契约 DTO/接口描述**，但不能加载
任意插件程序集。插件加载、JIT、依赖解析全部发生在独立 host 进程中。

### 2.2 插件 host 必须可重启

独立进程解决的是**崩溃隔离和运行时隔离**，不是安全沙箱：

- 插件死循环、栈溢出、`Environment.FailFast` 只会杀死 host；
- 客户端 supervisor 重启 host，重新拉取指标描述；
- 指标 host 不能访问交易客户端；策略 host 后续单独进程。
- .NET 线程无法安全强杀，因此超时/取消需要契约支持或进程级隔离（待定，见问题 3/4）。

### 2.3 性能目标

- 客户端 UI 线程不等待插件计算；
- 20,000 bars 初次计算不应造成图表卡顿；
- 实时更新不得每个 tick 全量 IPC；优先在 bar close 或节流后计算；
- 同一标的/周期/参数/bar 版本结果必须缓存；
- host 启动和内置指标预热要在后台完成，不能阻塞窗口显示。

## 3. 总体架构

```text
Avalonia Desktop (NativeAOT)
  ├─ IndicatorManager
  │    ├─ descriptor cache
  │    ├─ result cache (symbol|period|plugin|params|barVersion)
  │    └─ IndicatorHostClient
  │          │  TIP1 framed IPC
  │          ▼
  │    TqSdk.IndicatorHost (.NET 10, JIT/ReadyToRun)
  │          ├─ PluginLoader (AssemblyLoadContext)
  │          ├─ built-in F# indicator assemblies (只读)
  │          ├─ user F# indicator assemblies
  │          ├─ scheduler / cancellation
  │          └─ TIP1 server (UDS / named pipe)
  │
  └─ ChartScene ← ChartSeries（UI 线程应用结果）
```

后续策略：

```text
Desktop ── TIP1-style IPC ── TqSdk.StrategyHost (.NET/F#)
                                   └─ 事件/意图 → 客户端风控/交易接口
```

### 3.1 为什么内置指标也走 host

按确认的方向，内置和第三方不区分。好处是：

- 只有一套发现、参数、输出、缓存和错误处理；
- 内置指标也使用第三方插件将要使用的契约，边界更早被验证；
- 客户端不再保留第二套指标计算路径。

代价是启动和实时计算增加 IPC 开销，因此性能策略是 v1 的核心验收项。

### 3.2 新增模块

| 模块 | 语言 | 职责 |
|---|---|---|
| `TqSdk.Indicator.Contracts` | C#/F# | **插件 SDK**：`IIndicatorPlugin`、Bar、参数/输出描述、API 版本；第三方插件只依赖它 |
| `TqSdk.Host.Contracts` | C#/.NET | host/客户端之间共享：TIP1 帧/二进制、UDS/命名管道、插件清单、编译 DTO；不属于插件作者 API |
| `TqSdk.IndicatorHost` | C#/.NET | host 进程、插件加载、调度、IPC server、日志 |
| `TqSdk.IndicatorHost.Client` | C# | TIP1 客户端、连接/重连、请求超时、结果缓存协作 |
| `TqSdk.Indicator.Compiler` | C#/.NET | 独立短生命周期进程：FCS 编译 `.fs`/`.fsx`、诊断、缓存、校验 |
| `TqSdk.Indicators.BuiltIn` | F# | 内置指标插件程序集，走同一接口 |
| `TqSdk.Desktop` | C# | 指标列表/设置 UI、图表适配、host 生命周期 |
| `TqSdk.StrategyHost` | C#/F# | 后续策略进程，暂不实现 |

边界：

- Client 不引用 `TqSdk.Indicators.BuiltIn` 或任何用户插件实现；
- Contracts 不引用 Avalonia、SkiaSharp、网络、交易层；
- Host 不引用 Desktop；只引用 Contracts 和 F# 运行时；
- Host 不能持有 node/交易客户端；策略动作只能回到客户端再走现有风控/下单链路。

## 4. F# 指标插件契约

### 4.1 形态：生产加载 DLL，导入时可编译源码

运行时契约始终是**预编译 F# 程序集**：

```text
<tqsdk>/plugins/indicators/<id>/
  <id>.dll
  <id>.deps.json        # 可选
  manifest.json         # 身份/入口/版本/来源/源码哈希
  signature.ed25519     # 可选
```

同时提供两种导入方式：

1. **DLL 包直接安装**：插件作者/CI 已经编译好，适合正式分发；
2. **源码包导入**：用户提交 `.fs`/`.fsx` 源码，客户端调用
   `TqSdk.Indicator.Compiler`（FSharp.Compiler.Service）编译、校验、安装 DLL；
   运行时仍然只加载编译后的 DLL，不直接执行源码。

```text
源码导入
  → FCS 编译（隔离的 compiler 进程）
  → 编译诊断 / ABI / descriptor 校验
  → 写入编译缓存并安装 <id>.dll
  → IndicatorHost 运行时只加载 DLL
```

- 目标框架：`net10.0`；
- 引用 `TqSdk.Indicator.Contracts`；
- `FSharp.Core` 由 host 提供固定版本，插件包不应重复携带不同版本；
- host 为每个插件创建 `AssemblyLoadContext`，契约程序集共享到默认上下文；
- 同一程序集可以声明多个指标类型，但 v1 建议一个插件包一个指标，降低依赖冲突；
- 源码导入是“安装时编译”，不是每次启动执行 `.fsx`；编译产物按内容哈希缓存。

### 4.2 接口草案

```fsharp
namespace TqSdk.Indicator.Contracts

type Bar = {
    TimeMs: int64
    Open: float
    High: float
    Low: float
    Close: float
    Volume: float
}

type IndicatorParameter = {
    Id: string
    Label: string
    Kind: ParameterKind   // Int | Float | Bool | Enum
    Default: float
    Min: float
    Max: float
    Step: float
}

type IndicatorOutput = {
    Id: string
    Title: string
    Pane: string          // "main" or sub pane id
    Plot: PlotKind        // Line | Histogram | Band
    ColorDark: string option
    ColorLight: string option
}

type IndicatorDescriptor = {
    Id: string
    Name: string
    Version: string
    ApiVersion: int
    Parameters: IndicatorParameter list
    Outputs: IndicatorOutput list
}

type IIndicatorPlugin =
    abstract Descriptor: IndicatorDescriptor
    abstract Compute:
        bars: Bar[] *
        parameters: IReadOnlyDictionary<string, float> *
        cancellationToken: CancellationToken ->
        float[][]
```

- 输出通道与 `bars` 等长；`NaN` 表示不绘制。
- 插件不负责颜色主题最终决定，host/客户端可做明暗主题兜底。
- v1 只支持 `Line`/`Histogram`/`Band`；`Area`/`Markers` 后续增加。
- 一个插件最多输出 16 个通道、2 个副图；host 校验后返回。
- `Compute` 是同步纯计算；host 在后台线程执行，并传入 cancellation token。
  插件必须定期检查 token；不合作的插件只能通过 host 重启处理。

### 4.3 元数据：代码优先 + manifest

建议：

- **代码**提供 `Descriptor`（参数、输出、pane、颜色、默认值）；
- **manifest** 只保存安装/身份信息：id、version、entry assembly、entry type、
  apiVersion、来源/签名；
- host 加载程序集后校验 manifest 与 `Descriptor` 的 id/version 是否一致；
- 客户端不直接反射插件程序集，只通过 host 的 `list` 获取描述。

这样可以避免 manifest 和代码中的参数/输出定义漂移。

### 4.4 内置指标

`TqSdk.Indicators.BuiltIn` 使用同一 `IIndicatorPlugin`：

- EMA、SMA、BOLL、MACD、RSI、ATR、Donchian 逐个迁移；
- 打包在安装目录 `plugins/indicators/builtin/`，只读、默认启用；
- UI 仍可看到“内置”标签，但加载路径与用户插件一致；
- 用户不能卸载内置指标，但可以关闭显示。

现有 `TqSdk.Indicators` 的计算函数可作为迁移参考；迁移完成后客户端不再直接调用
这些函数。

### 4.5 源码导入与编译缓存

源码导入不改变运行时契约，只增加一个“安装时编译”步骤：

```text
用户选择 .fs/.fsx 源码包
  → TqSdk.Indicator.Compiler（独立短生命周期进程）
  → FCS 编译为 net10.0 DLL
  → 校验 IIndicatorPlugin/Descriptor/API 版本
  → 写入编译缓存
  → 原子安装到用户插件目录
  → IndicatorHost 只加载安装后的 DLL
```

编译缓存键：

```text
sha256(
  source files +
  compiler version +
  FSharp.Compiler.Service version +
  FSharp.Core version +
  contract version +
  target framework +
  allowed reference set
)
```

缓存目录建议：

```text
~/.local/share/tqsdk/cache/indicator-compile/<hash>/
  <id>.dll
  <id>.pdb
  compile.log
```

实现要求：

- compiler 进程按需启动，导入完成即退出；host 启动和日常图表运行不加载 FCS；
- 编译在独立进程执行，当前设置 wall-clock 超时，超时可终止整个 compiler 进程；
  内存上限和 OS 级沙箱待补；
- 编译器只传入契约程序集、FSharp.Core 和受控 BCL 引用；不提供 type provider
  程序集，不调用 MSBuild/`dotnet build`；
- 编译诊断（文件/行/错误码）原样显示到导入 UI，不把失败插件写进正式目录；
- 编译成功后由 host 首次加载/计算时校验 descriptor 和输出形状；
- 源码哈希变化会生成新缓存；编译器/契约升级会使旧缓存失效；
- 内置指标只使用构建期预编译 DLL，不在用户机器上编译。

源码包 v1 建议先支持单个 `.fs`/`.fsx` 文件；多文件项目、NuGet 依赖和
`.tqplugin` 压缩包放到后续阶段。

## 5. Host 进程与 TIP1 IPC

### 5.1 进程与启动

- 客户端启动时后台拉起 `TqSdk.IndicatorHost`，不阻塞主窗口；
- host 参数：`--transport unix|pipe --endpoint <path|name> --token <token>
  [--plugins <dir>]`；
- Linux 使用 Unix Domain Socket；Windows 使用 `NamedPipeServerStream`
  (`PipeOptions.CurrentUserOnly`)；TIP1 协议与传输层无关；
- UDS 文件权限 `0600`，命名管道限制当前用户；hello 时校验随机 token；
- host 通过 stdout 输出 `READY <transport> <address>` 供客户端判定就绪；
  业务数据只走连接，stdout/stderr 只放日志；
- `TqSdk.IndicatorHost.Client` 负责启动/停止/就绪检测；进程退出后客户端保留
  最后一次成功结果并标记 stale；
- 当前未强制每插件独立进程；host 崩溃/重启不影响 Desktop。

### 5.2 帧格式 `TIP1`

```text
u32 magic       = "TIP1"
u16 version     = 1
u16 kind        = REQUEST | RESPONSE | EVENT
u32 request_id
u32 header_len
u8  header[header_len]    // UTF-8 JSON
u32 payload_len
u8  payload[payload_len]  // little-endian binary
```

- JSON header：`op`、`plugin_id`、bar count、param count、output count、错误码；
- 二进制 payload：参数、OHLCV、输出通道，全部 `f64` 小端序；
- 单帧上限 8 MiB；超限断开连接；
- v1 客户端每个插件最多一个在途 compute，避免旧结果覆盖新结果；
- 每个响应带 `bar_version`，客户端丢弃过期结果。

### 5.3 操作

```text
hello         协议版本、host 版本、API 版本、token
list          扫描插件目录，返回 descriptor 列表
reload        重新扫描用户插件（后续热加载）
compute       bars + params -> output channels
uninstall     删除用户插件 DLL（拒绝 builtin.*，重启 host 生效）
cancel        请求协作取消（可选）
shutdown      正常退出
```

v1 不需要 `load/unload` 显式操作：host 在第一次 compute 时懒加载并在空闲时卸载；
程序集加载错误在 `list`/`compute` 响应中返回。

### 5.4 错误码

```text
BAD_MANIFEST
API_VERSION_MISMATCH
ASSEMBLY_LOAD
PLUGIN_TYPE
DESCRIPTOR_MISMATCH
LIMIT
CANCELLED
TIMEOUT
HOST_CRASH
INTERNAL
```

## 6. 指标接入原生图表

### 6.1 数据流

```text
bar close / period change / params change
  → client builds TIP1 compute request
  → host computes outputs
  → client validates (length, NaN/Inf, pane limits)
  → cache result
  → Dispatcher.UIThread.Post / timer applies ChartSeries
```

### 6.2 计算触发策略（当前实现）

- 首次加载/切周期/参数变化：全量 bars 计算；
- 实时行情：客户端对指标请求做 **750ms 节流**，不是每个 tick 一次 IPC；
- 每次请求带 generation / bar version，旧结果不会覆盖新场景；
- 客户端先画 K 线，指标结果到达后重建 series，不阻塞 UI 线程；
- 如果后续要求更实时的未完成 bar 预览，可以缩短节流或增加增量接口，
  但需要先做 20k bars 的 IPC/CPU 基准。

### 6.3 缓存与并发

缓存键：

```text
symbol | period | plugin_id | plugin_version | params_hash | last_closed_bar_time
```

- 插件输出不可变；同一键只计算一次；
- 切换标的保留最近 N 个结果；
- 新请求取消旧的同类请求；
- 图表 UI 线程只读取已完成结果，不等待 socket。

### 6.4 失败隔离

- 单个插件加载/计算失败：其他指标继续显示；设置页显示错误；
- host 整体崩溃：图表保留最后成功结果并标记 stale，supervisor 重启 host；
- 连续失败 3 次：自动禁用该插件，允许手动重试；
- 输出长度或通道数超限：拒绝结果，不污染当前 `ChartScene`。

## 7. 安全与信任模型（必须确认）

这是新方案最重要的未决点：**独立 .NET 进程并不等于安全沙箱**。

第三方 F#/.NET 插件可以：

- 读写用户文件；
- 打开网络连接；
- P/Invoke 任意系统 API；
- 读取环境变量、token 或交易账户配置；
- 消耗 CPU/内存。

进程隔离只能保证崩溃不拖垮客户端，不能防止恶意代码。可选策略：

| 策略 | 安全级别 | 成本 | 建议 |
|---|---|---|---|
| 只允许本地可信插件 | 低（用户自负） | 低 | v1 可接受 |
| 只允许签名/白名单插件 | 中 | 中 | 推荐的产品策略 |
| OS 沙箱 + 进程隔离 | 高 | 高 | 若发行第三方插件市场则必需 |
| 保留 WASM 作为不可信插件运行时 | 高 | 中 | 与本次方向冲突，暂不选 |

v1 建议：

- 不自动下载插件；
- 安装时显示“插件以当前用户权限运行”的警告；
- 支持 SHA-256 和 Ed25519 签名元数据，但先不做强制市场；
- 交易 host 与指标 host 分离，指标插件永远拿不到交易客户端。

如果第三方插件是面向外部开发者的分发生态，需要在本方案实施前确定 OS 沙箱方案。

## 8. 打包与部署

- `TqSdk.IndicatorHost` 使用 **self-contained .NET 10**（非 AOT）发布，随客户端安装；
  - 这样不要求用户预装 .NET，且插件可以 JIT 加载；
  - 代价是安装包增加运行时体积；
- 客户端仍是 NativeAOT，只引用契约程序集；
- 内置 F# 插件程序集随安装包发布到只读目录；
- 用户插件放在 `~/.local/share/tqsdk/plugins/indicators/`（或平台等价路径）；
- Linux x64 优先；Windows/macOS 在 IPC 和 F# 加载验证后补齐；
- host 缺失或启动失败时，K 线/交易继续工作，指标菜单显示“指标 host 离线”；
- F# 运行时和 `FSharp.Core` 由 host 固定，插件通过契约编译，不各自携带冲突版本。

## 9. 后续策略框架

指标框架稳定后，再复制边界做独立 `TqSdk.StrategyHost`：

- 策略插件实现 F# 契约，接收 `INIT/BAR/TICK/ORDER_UPDATE/TIMER/SHUTDOWN`；
- 插件只产生意图（下单、撤单、日志、信号），不直接访问交易客户端；
- 客户端统一做预检、风控、账户权限、审计，再调用现有交易接口；
- 策略 host 与指标 host 分开进程：指标崩溃不能影响策略，策略也不能读取指标插件内存；
- v1 只在 sim/回放验证，不接实盘。

## 10. 分阶段落地

### Phase 0：契约与 host 骨架

- `TqSdk.Indicator.Contracts`：Bar、descriptor、IIndicatorPlugin、API version（插件 SDK，不含 IPC）；
- `TqSdk.Host.Contracts`：TIP1 帧/传输、插件清单、编译 DTO；
- `TqSdk.IndicatorHost` 启动、插件目录扫描、F# 程序集发现；
- 单元测试：descriptor 校验、API 版本、程序集加载失败、路径穿越。

### Phase 1：内置指标走 IPC

- 迁移 EMA（先一个）；
- TIP1 客户端/host、hello/list/compute；
- 客户端把结果映射为 line；
- 后台启动、缓存、超时、host 重启；
- 验证 20k bars 初次计算与 bar close 更新；
- 再迁移 BOLL/MACD/RSI/ATR。

### Phase 2：第三方指标安装与源码导入

- 用户插件目录、manifest、程序集加载上下文；
- DLL 包直接安装；
- `TqSdk.Indicator.Compiler`：FCS 编译 `.fs`/`.fsx`、独立进程超时、缓存键；
- 源码导入 UI：选择文件、错误诊断、编译成功后原子安装；
- host 首次加载/计算时校验 descriptor/API/输出形状；
- 参数/输出/颜色设置 UI；
- 安装/卸载/禁用/错误详情；
- 签名/哈希/信任提示；
- 插件 SDK 模板与示例。

### Phase 3：策略框架

- 独立 `TqSdk.StrategyHost`、事件/意图契约、sim 调度；
- 交易 host 边界和审计。

F# DSL 明确不在当前路线；如未来重启，应单独做 ADR，不影响 v1 契约。

## 11. 验收标准

- 客户端启动后自动拉起指标 host，窗口不被阻塞；
- 内置 EMA/BOLL/MACD/RSI/ATR 全部通过 IPC 显示，客户端不再直接调用指标数学；
- 20k bars 初次计算 + 图表应用不造成可见卡顿；
- bar close 后指标在可接受延迟内更新；
- host 被 kill 后自动重启，客户端不崩溃，其他功能可用；
- 插件死循环/异常不会挂死 UI；至少能通过 host 重启恢复；
- 同一标的/周期/参数结果缓存命中，避免重复 IPC；
- NativeAOT 客户端 + self-contained host 的安装包在 Linux x64 启动通过。

## 12. 已实现与剩余决策

已实现：

- 单文件 `.fs`/`.fsx` 源码导入、FCS 编译、内容哈希缓存和 DLL 安装；
- 代码 Descriptor 作为参数/输出元数据，host 首次加载时校验；
- 随客户端附带 self-contained IndicatorHost 和 Compiler（不要求用户安装 .NET）；
- 指标请求 750ms 节流，host 离线时保留最后成功结果/隐藏指标，不在客户端保留
  F# fallback；
- 第三方插件与内置指标走同一 host 和接口。

仍待确认/实现：

1. **第三方插件信任模型**：用户插件是否视为“可信本地代码”，还是必须做签名
   白名单/OS 沙箱？如果要做外部插件市场，必须先决定沙箱方案。
2. **源码包格式**：当前只支持单文件；是否继续支持 `.fsproj`/多文件/
   `.tqplugin` 压缩包？
3. **进程隔离粒度**：当前一个指标 host 托管全部插件；是否升级为每第三方插件
   一个 worker 进程？
4. **策略 host**：后续策略使用独立进程，且插件只能产生意图，不能直接下单。


## 语言支持与安装路径

`IIndicatorPlugin` 是普通 .NET 接口，不限定语言：

| 语言 | 源码导入 | 预编译 DLL + 清单 |
|---|---|---|
| F# | 支持（FCS 编译 `.fs/.fsx`） | 支持 |
| C# | 暂不支持 | 支持（客户端导入 DLL 或 `compiler --dll`），示例 `board/native/samples/indicators-csharp/` |
| 其他 .NET 语言 | 暂不支持 | 支持（能生成 .NET 程序集即可） |

安装身份规则：DLL 文件名、清单 `pluginId`、host 路由 id 都以
`Descriptor.Id` 为准；一个 DLL 只允许一个公开、无参构造的插件类型。C# 示例的
构建、清单生成（含 Windows PowerShell）和信任注意事项见
[`samples/indicators-csharp/README.md`](../native/samples/indicators-csharp/README.md)；
模板解决方案入口是 `TqSdk.Indicator.CSharp.Template.slnx`。

Release 还会提供独立模板包（contracts 已复制进去）：

- `tqsdk-indicator-csharp-template-<ver>.zip`（C# 工程）；
- `tqsdk-indicator-fsharp-template-<ver>.zip`（F# 单文件脚本）。
语言/契约决策见 [ADR-0002](../../docs/ADR-0002-PLUGIN-CONTRACTS.md)。


## 插件完整性清单

compiler 安装用户 DLL 时会在同目录写入 `<plugin>.dll.manifest.json`：

```json
{
  "schemaVersion": 1,
  "pluginId": "user.template",
  "version": "1.0.0",
  "dllSha256": "...",
  "sourceSha256": "..."
}
```

host 在加载用户 DLL 前校验清单 schema 和 DLL SHA-256；清单 id 必须与插件
descriptor id 一致。compiler 在安装后实例化编译产物读取 `Descriptor.Id`，
用它命名 DLL 并写入清单，因此源文件名不会影响插件身份；早期版本按文件名
写清单 id（例如 `MultiEma.dll` 对 `user.multi-ema`），升级后重新导入一次
源码即可修复，compiler 会清理这类错名残留。

信任策略文件（`TQSDK_PLUGIN_TRUST`，默认
`~/.local/share/tqsdk/plugin-trust.json`）：

```json
{
  "schemaVersion": 1,
  "allowUnsigned": false,
  "requireManifest": true,
  "requireSignature": false,
  "trustedPlugins": [
    { "pluginId": "user.template", "dllSha256": "..." }
  ],
  "trustedKeys": [
    { "keyId": "release-key", "publicKeyPem": "-----BEGIN PUBLIC KEY-----..." }
  ]
}
```

- `allowUnsigned=true` 是本地开发默认；严格环境设 false；
- 指定 `trustedPlugins` 可按插件 id + DLL 哈希放行；
- 指定 `trustedKeys` 后，清单的 ECDSA P-256 签名会验证；
- compiler 支持 `--sign-key <pkcs8.pem> --key-id <id>` 给清单签名；
- 该机制是完整性和来源信任，不是 OS 沙箱；不可信第三方代码仍需外部沙箱。


## 多文件源码

导入时可在文件选择器中选择多个 `.fs/.fsx`，客户端按选择顺序传给 FCS；
F# 的模块/命名空间依赖顺序由用户负责。compiler 的缓存键和清单
`sourceSha256` 都覆盖整组源文件及文件名，任一个文件变化都会重新编译。
CLI 可重复传 `--source`：`--source helper.fs --source main.fs`；
`--id` 是可选的清理提示，安装 id 以插件 `Descriptor.Id` 为准。

预编译 DLL（C#/F# 等）用 `--dll` 安装，同样以 `Descriptor.Id` 命名并生成清单：

```bash
TqSdk.Indicator.Compiler --dll ./MyIndicator.dll --output-dir ~/.local/share/tqsdk/plugins/indicators
```


## StrategyHost 骨架

`TqSdk.StrategyHost` 是独立进程，通过同一 TIP1 传输层接收 `StrategyEvent`，
只返回 `StrategyDecision`/`StrategyIntent`。当前内置 `builtin.sma-cross` 示例，
支持 `list/start/event/stop`；host 不引用交易客户端，不能创建委托。

```text
Desktop / sim runner --TIP1--> StrategyHost --> IStrategyPlugin
                                              └─ TargetPosition/Open/Close 意图
```

客户端的意图执行、预检、风控和审计仍待接线；v1 只用于 sim/回放。


## 共享信任策略与插件管理（A2）

指标与策略现在共用 `TqSdk.Host.Contracts.PluginTrustPolicy`：

- 默认允许无签名插件（`allowUnsigned=true`）；严格模式可要求清单、哈希
  allowlist 或 ECDSA P-256 签名；
- `TQSDK_PLUGIN_TRUST` 指向信任 JSON；指标和策略 host 都在加载用户 DLL 前
  调用同一个 `Check(dll)`；
- 策略清单用 `TqSdk.Indicator.Compiler --strategy-dll <dll> --output-dir <dir>`
  生成，读取 `StrategyDescriptor.Id` 并写 `<id>.dll.manifest.json`；
- 图表菜单“插件管理…”/策略页“插件管理”打开统一窗口，列出指标和策略目录，
  显示清单/签名/哈希/允许状态，并支持生成清单、信任当前哈希、卸载；
- 默认目录：`~/.local/share/tqsdk/plugins/{indicators,strategies}`，可用
  `TQSDK_INDICATOR_PLUGINS`/`TQSDK_STRATEGY_PLUGINS` 覆盖。

清单/信任文件 fuzz 覆盖在 `tests/TqSdk.IndicatorHost.Tests/FuzzTests.cs`，
策略 IPC JSON/descriptor/影子账户 fuzz 在
`tests/TqSdk.StrategyHost.Tests/StrategyFuzzTests.cs`。
