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

## 5. 当前限制（A1/A2 之前）

1. **没有策略 UI**：客户端还不能选择/启动/停止策略，也不能执行意图；目前只有
   host + 客户端库和集成测试；
2. **没有信任机制**：无清单、无哈希 allowlist、无签名审批；
3. **没有逐笔 tick 明细**：`Tick` 事件暂无价格/数量字段；
4. **`Start`/`Stop` 异常会终止当前 host 连接**（`OnEvent` 异常只返回
   `STRATEGY_ERROR`，host 继续运行）；A1 会把生命周期异常隔离到单策略；
5. **没有私有依赖目录**：第三方 NuGet 依赖需要与插件 DLL 同目录并能被默认
   加载上下文解析，暂不保证复杂依赖。

## 6. 后续

- A1：策略工作台（选择/启停/参数/状态/日志/意图列表，意图→预检→风控→审计→模拟）；
- A2：策略清单 + 哈希/签名信任审批 UI，完成后才允许真实账户；
- 契约冻结前只做兼容性新增，破坏性改动递增 `ApiVersion`。
