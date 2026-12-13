# ADR-0002：插件契约 v1（指标/策略）与语言策略

- 状态：指标契约 v1 已冻结；策略契约 v1 候选（A1 工作台、A2 信任/清单已落地）
- 日期：2026-11-28
- 相关代码：
  [`board/native/src/TqSdk.Indicator.Contracts/`](../board/native/src/TqSdk.Indicator.Contracts/)、
  [`board/native/src/TqSdk.Strategy.Contracts/`](../board/native/src/TqSdk.Strategy.Contracts/)
- 相关文档：
  [原生插件系统](../board/docs/NATIVE_PLUGINS.md)、
  [策略插件指南](../board/docs/STRATEGY_PLUGINS.md)、
  [ADR-0001](ADR-0001-NATIVE-AVALONIA.md)

## 1. 背景

原生客户端已经落地指标插件（独立 `TqSdk.IndicatorHost` + FCS 源码编译）和
策略插件骨架（独立 `TqSdk.StrategyHost`，只接受事件、只返回意图）。在继续做
策略工作台和第三方插件之前，需要把三个问题定下来：

1. 指标/策略接口是否已经定型，第三方能否依赖？
2. 现有 F# 指标/策略实现与 C# 实现如何共存？
3. 第三方指标能否用 C# 写，源码导入和预编译 DLL 分别怎么走？

## 2. 决策

### 2.1 契约版本化

两个契约都用整型 `ApiVersion` 显式版本化：

- 指标：`IndicatorApi.Version = 1`，`Descriptor.ApiVersion` 必须等于它；
- 策略：`StrategyApi.Version = 1`，`Descriptor.ApiVersion` 必须等于它；
- 破坏性变更（删除/改名成员、改语义、改单位）必须递增 `Version`，host 拒绝
  不兼容描述符；
- 兼容性新增（新可选字段、新枚举值只在插件不产生时保持旧行为）保持同版本，
  并且必须有默认值，保证旧插件/旧客户端可加载；
- 契约程序集只放 DTO、接口和常量，不放实现、数学库、网络或 UI 依赖，保证
  NativeAOT 客户端与三方插件都能安全引用。

### 2.1.1 契约项目拆分

插件 SDK 与 host 内部协议分开：

| 项目 | 内容 | 谁引用 |
|---|---|---|
| `TqSdk.Indicator.Contracts` | `IIndicatorPlugin`、`IndicatorBar`、参数/输出描述、`IndicatorApi` | 指标插件作者、host |
| `TqSdk.Strategy.Contracts` | `IStrategyPlugin`、事件/意图/决策 DTO、`StrategyApi` | 策略插件作者、host |
| `TqSdk.Host.Contracts` | TIP1 帧/`TipHeader`/`TipCodec`、二进制 payload、UDS/命名管道、插件清单、编译结果 DTO | host、客户端、compiler；**插件作者不需要** |

`TqSdk.Strategy.Contracts` 不再依赖 `TqSdk.Indicator.Contracts`，策略插件模板
只需要复制一个 contracts 工程；指标插件模板也只复制精简后的
`TqSdk.Indicator.Contracts`。

**指标 v1 冻结**：从现在起至少一个 minor 版本内不做破坏性修改；新增能力通过
新接口/新可选字段完成。**策略 v1 候选**：A1（工作台）和 A2（信任审批）落地并
通过验收后冻结，在此之前只做加法。

### 2.2 语言中立，宿主只认 .NET 程序集

`IIndicatorPlugin` / `IStrategyPlugin` 是普通 .NET 接口，**不限定语言**：

- 内置指标用 F#（`TqSdk.Indicators.BuiltIn`），内置策略目前用 C#
  （`TqSdk.Strategies.BuiltIn`）；
- 第三方可以用 F#、C# 或任何能编译出 .NET 程序集的语言；
- 宿主通过 `AssemblyLoadContext` 加载 DLL、扫描公开无参构造的类型并实例化，
  语言在运行时不参与判断。

“源码导入”是**工具链能力**，不是契约能力：当前客户端的导入入口支持
`.fs/.fsx`（FSharp.Compiler.Service）和**预编译 `.dll`**（读取
`Descriptor.Id` 后安装并生成清单）。C# 源码的单文件导入需要 Roslyn 编译，
列为后续工作，不影响契约。插件作者使用四套模板解决方案（C#/F# × 指标/策略）：
[`samples/indicators-csharp/`](../board/native/samples/indicators-csharp/README.md)、
[`samples/strategies-csharp/`](../board/native/samples/strategies-csharp/README.md) 和
[`samples/strategies-fsharp/`](../board/native/samples/strategies-fsharp/README.md)
（F# 指标本身是单文件脚本，直接由客户端导入）。工程模板都包含插件工程与对应
contracts 工程；`scripts/package_plugin_templates.sh` 会生成内置 contracts 的
独立 zip，并由 release 流水线上传到 Release assets。

### 2.3 插件身份

- 身份唯一来源是插件自己声明的 `Descriptor.Id`；
- 安装文件名、清单 `pluginId`、host 路由键都必须取该值；
- 编译/安装工具不得用源文件名推导 id（0.4.2 之前的行为已修正）；
- 建议第三方使用 `user.` 前缀，内置保留 `builtin.` 前缀；
- 一个 DLL 只允许一个公开、无参构造的插件类型，避免“一个清单对多个身份”。

### 2.4 信任与隔离

| 维度 | 指标 | 策略 |
|---|---|---|
| 进程隔离 | 独立 `IndicatorHost` | 独立 `StrategyHost` |
| 清单/哈希校验 | 有（可选严格模式） | **暂无** |
| ECDSA 签名 | 有（`--sign-key`，trustedKeys） | **暂无** |
| 插件目录 | `<LocalAppData>/tqsdk/plugins/indicators` | `<LocalAppData>/tqsdk/plugins/strategies` |
| 卸载 | 设置窗口卸载（删除 DLL/清单） | 重启 host 释放 DLL |
| 交易权限 | 无（纯计算） | 只能返回意图，不能下单 |

进程隔离解决的是**崩溃隔离和运行时隔离**，不是 OS 沙箱：插件以当前用户权限
运行，可以访问用户可访问的文件/网络。只安装可信代码。

**策略信任是 A2 的硬前置**：A2 已复用指标清单/签名格式实现统一
`PluginTrustPolicy`、策略清单生成（compiler `--strategy-dll`）和指标/策略
统一插件管理页。默认 `allowUnsigned=true` 仅用于本地开发；真实资金账户
必须启用严格模式并完成审批。真实执行链路仍未接入（A1 仅影子模拟）。

### 2.5 策略执行边界与可视化

- `StrategyHost` 永远不持有交易客户端、账户凭据或下单 API；
- 插件返回 `StrategyDecision`（意图 + 日志），客户端负责参数校验、预检、
  风控、审计、下单/撤单与状态同步；
- 客户端必须能在**不信任插件内部状态**的前提下重建策略行为：买卖点、订单、
  成交、权益、手续费曲线都从客户端自己的意图/委托/成交/账户事件生成；
- 策略可在 `StrategyDescriptor.Plots` 声明指标线，并在每根 bar 的
  `StrategyDecision.Plots` 返回采样值；客户端按 `StrategyPlotPane` 画到主图/副图，
  不读取插件内部状态；
- 策略可视化页面（A1）只消费这些事件流，不读取插件内存，也不把插件日志当作
  成交事实；A1 的实现是独立策略页 + 本地影子账户，按 bar 收盘驱动并绘制
  B/S 买卖点，完全不调用 node 交易接口。

### 2.6 依赖与打包

- 插件只能依赖 .NET 运行时与 `TqSdk.*.Contracts`；第三方 NuGet 依赖暂不保证
  可解析（host 只从自身目录和插件目录解析），需要时再设计插件私有依赖目录；
- 内置指标/策略 DLL 与 host 一起打包；用户插件不进入安装包；
- NativeAOT 客户端不加载插件程序集，只引用契约 DTO。

## 3. 后果

- 第三方可以按 v1 契约开发和测试；升级契约时以 `ApiVersion` 判断兼容性；
- C# 指标不需要等 Roslyn 编译支持，用预编译 DLL + 清单即可上线；
- 策略在 A2 之前只能用于模拟/回放，这是有意的安全边界；
- 文档、示例和 CI 需要同时覆盖 F# 与 C# 两条路径（本 ADR 附带的 C# 指标示例
  已由 `TqSdk.IndicatorHost.Tests` 端到端验证）。

## 4. 待决事项

1. ~~策略清单格式是否复用 `IndicatorPluginManifest`~~（已决定：复用同一格式，
   `PluginTrustPolicy` 同时服务指标与策略）；
2. 每个第三方插件独立 worker 进程的粒度与成本；
3. C# 源码导入（Roslyn）是否值得做，还是只维护预编译 DLL 路径；
4. 插件私有 NuGet 依赖的解析目录与冲突策略。
