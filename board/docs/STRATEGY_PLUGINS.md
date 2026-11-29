# 策略插件指南（v1）

- 状态：契约已实现，v1 候选；策略工作台（A1）和信任审批（A2）未完成
- 日期：2026-11-28
- 适用：`board/native` 原生客户端
- 相关：
  [插件契约 ADR](../../docs/ADR-0002-PLUGIN-CONTRACTS.md)、
  [原生插件系统](NATIVE_PLUGINS.md)、
  [架构](NATIVE_ARCHITECTURE.md)
- C# 模板解决方案：
  [`samples/strategies-csharp/`](../native/samples/strategies-csharp/README.md)
- F# 模板解决方案：
  [`samples/strategies-fsharp/`](../native/samples/strategies-fsharp/README.md)
- Release 模板包：`tqsdk-strategy-csharp-template-<ver>.zip`、
  `tqsdk-strategy-fsharp-template-<ver>.zip`（contracts 已内置）

> 安全边界：`StrategyHost` 只能产生**意图**，不持有账户凭据、不能下单。
> 当前策略**没有**清单/哈希/签名校验；在 A2 完成前，禁止把第三方策略接入
> 真实资金账户，只用于模拟或回放。

## 1. 运行模型

```
Desktop/客户端
   │  TIP1（UDS / Windows named pipe，token 认证）
   ▼
TqSdk.StrategyHost（独立进程）
   ├─ 内置策略：TqSdk.Strategies.BuiltIn.dll（C#）
   └─ 用户策略：<LocalAppData>/tqsdk/plugins/strategies/*.dll
```

- 客户端把行情/账户/计时事件发给 host，host 调用插件，返回
  `StrategyDecision`（意图 + 日志）；
- 客户端负责把意图转成预检、风控、审计、委托/撤单、状态同步；host 不接触
  交易 API；
- host 崩溃不会带走客户端；客户端重启 host 后重新 `list`/`start`；
- 一个连接内请求串行处理，事件按到达顺序进入插件，插件实例不需要考虑并发。

## 2. 契约

代码：`board/native/src/TqSdk.Strategy.Contracts/StrategyContracts.cs`。

### 2.1 IStrategyPlugin

```csharp
public interface IStrategyPlugin
{
    StrategyDescriptor Descriptor { get; }
    void Start(IReadOnlyDictionary<string, double> parameters);
    StrategyDecision OnEvent(StrategyEvent value, CancellationToken cancellationToken);
    void Stop();
}
```

- 实现类必须**公开**且有**无参构造函数**；
- 一个 DLL 可以有多个策略类型，但 `Descriptor.Id` 必须全局唯一；
- `Start` 在每次启动时调用一次，参数已按 `Descriptor.Parameters` 合并默认值；
- `OnEvent` 每个事件调用一次，必须尽快返回并检查取消标记；
- `Stop` 在停止、断连或 host 退出时调用；不要依赖它做持久化。

### 2.2 描述符与限制

```csharp
new StrategyDescriptor(
    "user.my-strategy",     // 全局唯一；建议 user. 前缀
    "我的策略",
    "1.0.0",
    StrategyApi.Version,    // 必须为 1
    [ new StrategyParameterDescriptor("fast", "快线", 5, 2, 200, 1) ],
    [ "SHFE.rb2701" ]);     // 1..8 个合约
```

- 参数 ≤ **8** 个；合约 ≤ **8** 个；`ApiVersion` 必须等于 `StrategyApi.Version`；
- 参数 `Id` 唯一，`Min ≤ Default ≤ Max`，宿主/客户端按 `Step` 渲染；
- 合约必须显式列出，host 不猜测品种。

### 2.3 事件

```csharp
public enum StrategyEventKind { Bar, Tick, OrderUpdate, Timer, Shutdown }

public sealed record StrategyEvent(
    StrategyEventKind Kind,
    string Symbol,
    StrategyBar? Bar,
    StrategyState State,
    string? Text = null);
```

- `Bar`：`Bar` 字段带 OHLCV（Unix 毫秒时间）；策略的主要输入；
- `Tick` / `OrderUpdate` / `Timer`：当前只带 `Symbol`、`State` 和可选 `Text`，
  没有逐笔明细；需要更多字段时按 ADR-0002 的兼容规则扩展；
- `Shutdown`：客户端准备退出，策略应尽快返回空决策；
- `State`：客户端给出的策略视角状态（净持仓、权益、更新时间），**不是**账户
  真相；策略不应把它当作成交回报，也不应假设它实时精确。

### 2.4 意图

```csharp
public enum StrategyIntentKind { TargetPosition, Open, Close, CancelAll, Log }

public sealed record StrategyIntent(
    StrategyIntentKind Kind,
    string Symbol,
    double Quantity,
    string? Reason = null,
    string? Text = null);
```

| Kind | 语义 | Quantity |
|---|---|---|
| `TargetPosition` | 目标净持仓，正多负空，0 平仓 | 手数（有符号） |
| `Open` | 开仓 | 正数 |
| `Close` | 平仓 | 正数 |
| `CancelAll` | 撤销该合约全部挂单 | 忽略 |
| `Log` | 只写策略日志 | 忽略 |

`StrategyDecision.Intents` 是一次事件的全部意图；`Log` 是本次事件的说明。
意图只是**建议**：客户端会做参数/资金/风控校验，可能拒绝或部分执行。

## 3. 写一个策略

### 3.1 C# 示例

内置的 `builtin.sma-cross` 就是完整 C# 实现：

```csharp
public sealed class SmaCrossStrategy : IStrategyPlugin
{
    public StrategyDescriptor Descriptor { get; } = new(
        "builtin.sma-cross", "均线交叉示例", "1.0.0", StrategyApi.Version,
        [ new StrategyParameterDescriptor("fast", "快线", 5, 2, 200, 1),
          new StrategyParameterDescriptor("slow", "慢线", 20, 3, 500, 1) ],
        [ "SHFE.rb2701" ]);

    public void Start(IReadOnlyDictionary<string, double> parameters) { /* 读参数，清状态 */ }

    public StrategyDecision OnEvent(StrategyEvent value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.Kind != StrategyEventKind.Bar || value.Bar is not { } bar)
            return new StrategyDecision([]);
        // ... 计算信号
        return new StrategyDecision([
            new StrategyIntent(
                StrategyIntentKind.TargetPosition, value.Symbol, 1, "fast crossed above slow")
        ]);
    }

    public void Stop() { /* 释放状态 */ }
}
```

源码：`board/native/src/TqSdk.Strategies.BuiltIn/SmaCrossStrategy.cs`。

策略工程只需引用 `TqSdk.Strategy.Contracts`（它不再依赖指标 contracts），
目标框架与 host 一致（当前 `net10.0`）。可直接使用两套模板解决方案：

- C#：[`samples/strategies-csharp/`](../native/samples/strategies-csharp/README.md)，复制
  `SmaCrossTemplateStrategy.cs` 修改即可；
- F#：[`samples/strategies-fsharp/`](../native/samples/strategies-fsharp/README.md)，复制
  `SmaCrossTemplateStrategy.fs` 修改即可。

两套模板的解决方案都包含插件工程和 contracts 依赖；Release 还会提供已内置
contracts 的独立 zip（见上文）。

### 3.2 F# 示例

F# 同样直接实现接口，编译成普通 DLL：

```fsharp
namespace UserStrategies

open TqSdk.Strategy.Contracts

type MyStrategy() =
    let descriptor =
        StrategyDescriptor(
            "user.my-strategy", "我的策略", "1.0.0", StrategyApi.Version,
            [| StrategyParameterDescriptor("fast", "快线", 5.0, 2.0, 200.0, 1.0) |],
            [| "SHFE.rb2701" |])

    let noIntents: System.Collections.Generic.IReadOnlyList<StrategyIntent> = [||]

    interface IStrategyPlugin with
        member _.Descriptor = descriptor
        member _.Start(parameters) = ()
        member _.OnEvent(value, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            if value.Kind <> StrategyEventKind.Bar then
                StrategyDecision(noIntents)
            else
                match value.Bar with
                | null -> StrategyDecision(noIntents)
                | bar -> StrategyDecision(noIntents, sprintf "收到 bar %.2f" bar.Close)
        member _.Stop() = ()
```

## 4. 安装与运行

### 4.1 安装

用户策略目录：

- Linux：`~/.local/share/tqsdk/plugins/strategies/`
- Windows：`%LOCALAPPDATA%\tqsdk\plugins\strategies\`

可用 `TQSDK_STRATEGY_PLUGINS` 覆盖。把编译好的 DLL（及其依赖）放进该目录，
重启客户端/host；host 会扫描顶层 `*.dll`，跳过 `TqSdk.Strategy.Contracts.dll`、
`TqSdk.StrategyHost*`、`TqSdk.Indicator.Contracts.dll`。构建和安装步骤见
[`samples/strategies-csharp/README.md`](../native/samples/strategies-csharp/README.md)。

> 当前没有策略清单和签名。放进去的 DLL 会被直接加载执行；只放可信代码。
> F# 策略所需的 `FSharp.Core.dll` 随 StrategyHost 一起分发（`host/strategy/`），
> 用户只需要放自己的插件 DLL。如果插件用更新的 F# SDK 编译、需要更高版本的
> `FSharp.Core`，可把匹配的 `FSharp.Core.dll` 与插件 DLL 放到同一策略目录，
> host 会优先从用户目录解析。

### 4.2 手动运行 host

```bash
TQSDK_STRATEGY_PLUGINS=/tmp/strategies \
  ./host/strategy/TqSdk.StrategyHost --transport unix --endpoint /tmp/tqsdk-strategy.sock
```

启动后 stderr 会打印 `strategies=N errors=M user=...`，stdout 打印
`READY unix /tmp/tqsdk-strategy.sock`。客户端用 `StrategyHostClient`
（`list/start/event/stop/shutdown`）连接。

### 4.3 自测清单

- `list` 能看到 `Descriptor.Id`，参数/合约数量在限制内；
- `start` 后喂 `Bar` 事件，返回的意图符号/数量符合预期；
- 重复 `start/stop` 不泄漏状态；
- 异常输入（无 `Bar` 的 `Bar` 事件、未知 symbol）不崩溃；
- 断连后 host 仍可重新接受连接。

自动化参考：`board/native/tests/TqSdk.StrategyHost.Tests/StrategyHostIntegrationTests.cs`。

## 5. 策略工作台（A1）

独立“策略”工作区页面（固定页 id `strategy-workbench`，首次启动自动创建，
布局可像其他页面一样保存/恢复）：

- **策略列表**：从 StrategyHost `list` 读取，显示名称/id/版本；参数按 descriptor
  生成输入框，每个策略独立选择运行周期（1m/3m/5m/15m/30m/1h/1d）；
- **回测合约**：策略页可为每个策略单独输入/选择回测合约，支持普通合约、
  主连 `KQ.m@SHFE.rb`、指数 `KQ.i@SHFE.rb` 以及同品种实际合约候选；选择
  在启动时生效，停止后可重选再启动；
- **启动/停止**：每个策略独立 start/stop；重复启动会被拒绝，停止后保留本次
  运行的日志、意图、成交和权益曲线用于复盘；
- **影子模拟**：A1 **不向 node 下单**。`StrategyIntent` 只进入本地
  `ShadowStrategyAccount`，按最新 bar 收盘价立即成交；计算持仓、已实现/浮动盈亏、
  手续费、权益、最大回撤和逐笔成交；
- **行情驱动**：启动时按策略 descriptor 的 1–8 个合约加载最近约 500 根 bar
  做历史预热，之后每 2 秒按该策略周期读取最新 K 线并只喂入新收盘 bar；
- **指标线**：策略通过 `StrategyDescriptor.Plots` 声明自己使用的指标线，
  通过每根 bar 的 `StrategyDecision.Plots` 返回 `PlotId/Value`；客户端按
  `PlotPane.Main/Sub` 叠加到主图或策略副图，并在左上角显示图例。内置
  `builtin.sma-cross` 会输出 `fast`/`slow` 两条均线。旧策略不声明 `Plots`
  时仍可运行，只是不画指标线；
- **可视化**：策略页内嵌首个合约的 K 线，按影子成交叠加 B/S 买卖点；监控面板
  提供日志、意图、成交、权益曲线和统计；
- **限制**：轮询不是逐 tick 精确回放，未模拟滑点/部分成交/保证金；这些属于
  后续 sim/回放阶段。工作台只使用影子账户，不存在误触真实委托的路径。

相关代码：`TqSdk.Strategy.Trading`（影子账户/会话）、`StrategyController`
（host 生命周期、bar 轮询、预热）、`StrategyWorkbenchWidgets`、`StrategyChartWidget`。

## 6. 插件信任与清单（A2）

指标和策略共用同一套清单/信任策略：

- 默认 `allowUnsigned=true`，本地开发可直接加载未签名插件；
- `TQSDK_PLUGIN_TRUST` 指向策略文件（默认
  `~/.local/share/tqsdk/plugin-trust.json`），可设置
  `requireManifest`、`requireSignature`、`trustedPlugins`、`trustedKeys`；
- 清单是 `<dll>.manifest.json`，包含 schemaVersion/pluginId/version/dllSha256/
  sourceSha256/keyId/signature；host 加载前校验 DLL 哈希，严格模式还会校验
  ECDSA P-256 签名；
- 策略清单 id 必须与 `StrategyDescriptor.Id` 一致；不一致的 DLL 会被 host
  拒绝并写入 stderr 诊断；
- 策略 DLL 生成清单：

```bash
TqSdk.Indicator.Compiler --strategy-dll ./MyStrategy.dll \
  --output-dir ~/.local/share/tqsdk/plugins/strategies
```

- 统一插件管理：图表右上角菜单“插件管理…”或策略页“插件管理”按钮，可查看
  指标/策略目录、清单/签名/哈希状态，生成清单、把当前哈希加入 allowlist、
  卸载插件。严格模式下未信任插件会显示拒绝原因；
- 信任策略文件示例：

```json
{
  "schemaVersion": 1,
  "allowUnsigned": false,
  "requireManifest": true,
  "requireSignature": false,
  "trustedPlugins": [
    { "pluginId": "user.csharp-sma-cross", "dllSha256": "…" }
  ],
  "trustedKeys": []
}
```

默认允许未签名不等于安全沙箱：插件仍以当前用户权限运行，进程隔离只提供
崩溃隔离。真实账户执行前必须切到严格模式并完成审批。

## 7. 当前限制

1. 影子模拟未接 node 委托/风控/审计；切 sim 是下一阶段；
2. 轮询按 K 线收盘驱动，不保证 tick 级顺序；`Tick` 事件暂无价格/数量；
3. `Start`/`Stop` 异常仍可能终止当前 host 连接（`OnEvent` 异常返回
   `STRATEGY_ERROR`，host 继续运行）；单策略异常隔离待补；
4. 第三方 NuGet 依赖需与插件 DLL 同目录并能被默认加载上下文解析。

## 8. 后续

- 影子验收通过后接 node sim：意图→预检→风控→审计→模拟委托；
- 真实账户前强制严格信任模式；
- 契约冻结前只做兼容性新增，破坏性改动递增 `ApiVersion`。
