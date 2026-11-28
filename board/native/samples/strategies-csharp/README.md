# C# 策略插件模板

`TqSdk.Strategy.CSharp.Template.slnx` 是一个可直接打开、编译、安装的策略插件
模板解决方案，包含：

```
strategies-csharp/
├── TqSdk.Strategy.CSharp.Template.slnx
├── TqSdk.Sample.CSharpStrategy.csproj   # 插件工程
├── SmaCrossTemplateStrategy.cs          # 模板 + 可运行示例
└── ../../src/TqSdk.Strategy.Contracts/   # 契约依赖（解决方案内）
```

策略契约是普通 .NET 接口（`IStrategyPlugin`），不限定语言；本模板用 C#。
只需要引用 `TqSdk.Strategy.Contracts`，目标框架与 host 一致（当前 `net10.0`）。

> 安全边界：`TqSdk.StrategyHost` 只能产生**意图**，不能下单。当前策略没有
> 清单/哈希/签名校验（A2 待补），只安装可信 DLL，且只用于模拟/回放。

Release 资产里的 `tqsdk-strategy-csharp-template-<version>.zip` 已经内置
contracts 工程；仓库内的模板则通过下方 `dotnet build` 使用源码树里的 contracts。

## 构建

```bash
cd board/native/samples/strategies-csharp
dotnet build -c Release
```

产物：

```
bin/Release/net10.0/TqSdk.Sample.CSharpStrategy.dll
```

## 安装

默认用户策略目录（可用 `TQSDK_STRATEGY_PLUGINS` 覆盖）：

- Linux：`~/.local/share/tqsdk/plugins/strategies/`
- Windows：`%LOCALAPPDATA%\tqsdk\plugins\strategies\`

```bash
mkdir -p ~/.local/share/tqsdk/plugins/strategies
cp bin/Release/net10.0/TqSdk.Sample.CSharpStrategy.dll \
   ~/.local/share/tqsdk/plugins/strategies/
```

重启客户端/StrategyHost 后，host 会扫描该目录的 `*.dll`（跳过
`TqSdk.Strategy.Contracts.dll`、`TqSdk.StrategyHost*`、
`TqSdk.Indicator.Contracts.dll`），加载其中公开、无参构造的
`IStrategyPlugin` 类型。

当前没有策略工作台 UI；可以用 `TqSdk.StrategyHost.Client` 或手动启动 host
验证：

```bash
TQSDK_STRATEGY_PLUGINS=/tmp/strategies \
  ./host/strategy/TqSdk.StrategyHost --transport unix --endpoint /tmp/tqsdk-strategy.sock
```

## 改成自己的策略

1. 复制 `SmaCrossTemplateStrategy.cs`，修改类名；
2. 修改 `Descriptor.Id`（全局唯一，建议 `user.` 前缀）、名称、版本；
3. 修改参数（≤8 个）和合约（1–8 个）；
4. 在 `OnEvent` 里实现逻辑：只返回 `StrategyIntent`，不直接下单；
5. 用 `dotnet build` 重新编译并替换插件目录里的 DLL。

契约细节（事件、状态、意图语义、限制）见
[`../../../docs/STRATEGY_PLUGINS.md`](../../../docs/STRATEGY_PLUGINS.md)，
语言/版本决策见
[`../../../../docs/ADR-0002-PLUGIN-CONTRACTS.md`](../../../../docs/ADR-0002-PLUGIN-CONTRACTS.md)。

## 仓库外使用

模板解决方案通过相对路径引用仓库里的 `TqSdk.Strategy.Contracts` 工程。
把模板复制到仓库外时，任选一种方式提供契约引用：

- 同时复制 `board/native/src/TqSdk.Strategy.Contracts/`，并修正
  `TqSdk.Sample.CSharpStrategy.csproj` 的 `ProjectReference`；
- 或改为引用已安装客户端里的契约 DLL（随客户端发布）：

```xml
<ItemGroup>
  <Reference Include="TqSdk.Strategy.Contracts">
    <HintPath>$(TqSdkNativeDir)/host/TqSdk.Strategy.Contracts.dll</HintPath>
  </Reference>
</ItemGroup>
```

```bash
dotnet build -c Release -p:TqSdkNativeDir=/path/to/tqsdk-native
```

契约版本必须与客户端一致（`StrategyApi.Version`）；不兼容的描述符会被
host 拒绝加载。


## 生成清单 / 信任审批

预编译策略 DLL 可以只复制到用户策略目录，再用 compiler 生成清单：

```bash
TqSdk.Indicator.Compiler --strategy-dll ./bin/Debug/net10.0/YourStrategy.dll \
  --output-dir ~/.local/share/tqsdk/plugins/strategies
```

客户端“插件管理…”会显示清单/签名/哈希状态；严格信任模式下点击“信任此版本”
把当前 DLL 哈希加入 allowlist。默认 `allowUnsigned=true`，方便本地调试。
