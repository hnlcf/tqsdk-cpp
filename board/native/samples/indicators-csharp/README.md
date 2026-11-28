# C# 指标插件模板

`TqSdk.Indicator.CSharp.Template.slnx` 是一个可直接打开、编译、安装的指标插件
模板解决方案，包含插件工程和契约依赖：

```
indicators-csharp/
├── TqSdk.Indicator.CSharp.Template.slnx
├── TqSdk.Sample.CSharpIndicator.csproj   # 插件工程
├── CSharpEmaPlugin.cs                    # 示例（同时也是模板起点）
└── ../../src/TqSdk.Indicator.Contracts/   # 契约依赖（解决方案内）
```

`CSharpEmaPlugin` 演示用 **C#** 实现第三方指标。指标契约 `IIndicatorPlugin`
是普通 .NET 接口，不限定语言：F#、C#（以及 VB 等）编译出的程序集都可以被
`TqSdk.IndicatorHost` 加载。

安装有两条路径：

1. **客户端导入（推荐）**：指标菜单 →“导入指标插件…”，选择编译好的 DLL。
   客户端会读取 DLL 里的 `Descriptor.Id`，安装为 `<id>.dll` 并自动生成清单；
2. **手动安装**：按下面的步骤复制 DLL、生成清单，适合没有客户端或需要签名
   分发的场景。

源码导入目前只接受 `.fs/.fsx`（FSharp.Compiler.Service）；C# 走“模板工程 +
编译 DLL”的路径，单文件 Roslyn 编译是后续独立工作，见
[ADR-0002](../../../../docs/ADR-0002-PLUGIN-CONTRACTS.md)。

Release 资产里的 `tqsdk-indicator-csharp-template-<version>.zip` 已经内置
contracts 工程；仓库内的模板则通过下方 `dotnet build` 使用源码树里的 contracts。

## 构建

```bash
cd board/native/samples/indicators-csharp
dotnet build -c Release          # 或在 IDE 中打开 TqSdk.Indicator.CSharp.Template.slnx
```

产物：

```
bin/Release/net10.0/TqSdk.Sample.CSharpIndicator.dll
```

## 手动安装

默认用户插件目录：

- Linux：`~/.local/share/tqsdk/plugins/indicators/`
- Windows：`%LOCALAPPDATA%\tqsdk\plugins\indicators\`

安装文件名建议使用插件自己的 id（`Descriptor.Id`，本例为 `user.csharp-ema`），
host 以清单和 `Descriptor.Id` 为准，文件名只影响排查：

```bash
cp bin/Release/net10.0/TqSdk.Sample.CSharpIndicator.dll \
   ~/.local/share/tqsdk/plugins/indicators/user.csharp-ema.dll
```

然后生成清单 `<dll>.manifest.json`（与 DLL 同目录）。`dllSha256` 必须是 DLL 的
小写 SHA-256：

```bash
cd ~/.local/share/tqsdk/plugins/indicators
sha256sum user.csharp-ema.dll
```

```json
{
  "schemaVersion": 1,
  "pluginId": "user.csharp-ema",
  "version": "1.0.0",
  "dllSha256": "<sha256sum 输出的小写哈希>"
}
```

Windows PowerShell：

```powershell
$dir = "$env:LOCALAPPDATA\tqsdk\plugins\indicators"
$dll = Join-Path $dir "user.csharp-ema.dll"
Copy-Item .\bin\Release\net10.0\TqSdk.Sample.CSharpIndicator.dll $dll -Force
$hash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLower()
@{
  schemaVersion = 1
  pluginId = "user.csharp-ema"
  version = "1.0.0"
  dllSha256 = $hash
} | ConvertTo-Json | Set-Content "$dll.manifest.json" -Encoding utf8
```

重启客户端（或让指标 host 重启）后，指标菜单里会出现“C# 双均线 EMA”。

## 改成自己的指标

1. 复制并重命名 `CSharpEmaPlugin.cs`；
2. 修改类名、`Descriptor.Id`（全局唯一，建议 `user.` 前缀）、名称和版本；
3. 修改参数（≤8 个）与输出（1–16 个）；
4. 在 `Compute` 中实现算法：输出数组数量等于 `Descriptor.Outputs.Length`，
   每个数组长度等于 bar 数量，预热期用 `double.NaN`；
5. `dotnet build -c Release` 后用客户端“导入指标插件…”选择新 DLL。

## 仓库外使用

模板解决方案通过相对路径引用仓库里的 `TqSdk.Indicator.Contracts` 工程。
把模板复制到仓库外时，任选一种方式提供契约引用：

- 同时复制 `board/native/src/TqSdk.Indicator.Contracts/`，并修正
  `TqSdk.Sample.CSharpIndicator.csproj` 的 `ProjectReference`；
- 或改为引用已安装客户端里的契约 DLL（随客户端发布）：

```xml
<ItemGroup>
  <Reference Include="TqSdk.Indicator.Contracts">
    <HintPath>$(TqSdkNativeDir)/host/TqSdk.Indicator.Contracts.dll</HintPath>
  </Reference>
</ItemGroup>
```

```bash
dotnet build -c Release -p:TqSdkNativeDir=/path/to/tqsdk-native
```

契约版本必须与客户端一致（`IndicatorApi.Version`）；不兼容的描述符会被
host 拒绝加载。

## 规则

- `Descriptor.Id` 必须全局唯一，且清单 `pluginId` 必须与它完全一致；
- 正好一个公开、无参构造的 `IIndicatorPlugin` 类型（一个 DLL 一个插件）；
- `ApiVersion` 使用 `IndicatorApi.Version`（当前 1）；
- 参数 ≤ 8 个，输出 1–16 个，非 `main` pane ≤ 2 个；
- 输出数组数量 = `Descriptor.Outputs.Length`，每个数组长度 = bar 数量；
- 预热期用 `double.NaN`，并定期检查 `CancellationToken`；
- 插件只做纯计算：不要访问文件、网络、交易接口或 UI；进程隔离只保证崩溃
  隔离，不是安全沙箱，只安装可信 DLL；
- 需要强信任时，把 DLL 哈希或签名公钥写进
  `~/.local/share/tqsdk/plugin-trust.json`，见 `board/docs/NATIVE_PLUGINS.md`。

## 与 F# 模板的关系

`../indicators/MultiEma.fs` 是同一算法的 F# 源码版，可由客户端直接导入编译；
本示例用于说明 C#/预编译 DLL 的路径。两者的 `Descriptor` 结构、参数校验和
输出约束完全一致。
