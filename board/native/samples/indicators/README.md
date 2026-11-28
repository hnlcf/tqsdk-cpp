# 第三方指标模板与使用说明

本目录提供可直接导入 TqSdk Native 客户端的 F# 指标源码：

| 文件 | 用途 |
|---|---|
| [`IndicatorTemplate.fs`](IndicatorTemplate.fs) | 通用模板：SMA + 振荡输出，带完整注释，复制后改成自己的指标 |
| [`MultiEma.fs`](MultiEma.fs) | 多均线 EMA 示例：6 个周期参数、6 条输出曲线 |

两个文件都必须只依赖 `TqSdk.Indicator.Contracts` 和 FSharp.Core，不能引入 NuGet 包或 UI/交易/网络代码。

## 快速开始

1. 启动客户端，连接 node；
2. 打开图表工具栏的“指标 / 副图”菜单；
3. 点击“导入指标源码…”；
4. 选择 `IndicatorTemplate.fs` 或 `MultiEma.fs`；
5. 客户端调用 FSharp.Compiler.Service 编译并安装 DLL；
6. 导入成功后，在指标列表对应项右侧点击“设置”；
7. 在设置窗口中调整输入参数，以及每个输出的显示、pane、线型、粗细和颜色。

导入时需要保证指标 host 已启动；编译/安装完成后 host 会自动重启并重新加载插件。

## 模板结构

一个指标插件由四部分组成：

```fsharp
namespace UserIndicators

open TqSdk.Indicator.Contracts

type MyPlugin() =                         // 1. 无参构造函数
    let descriptor = ...                  // 2. 指标/参数/输出描述

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor  // 3. 暴露 descriptor

        member _.Compute(bars, parameters, cancellationToken) =
            ...                           // 4. 返回 double[][]
```

客户端通过反射查找实现 `IIndicatorPlugin` 且有无参构造函数的类型。一个源码文件可以包含多个插件类型，但建议一个文件只放一个插件。

## 输入参数

参数用 `IndicatorParameterDescriptor` 声明：

```fsharp
IndicatorParameterDescriptor(
    "period",                    // 参数 ID，settings JSON 的 key，必须唯一
    "计算周期",                  // UI 标签
    IndicatorParameterKind.Int,  // Int / Float / Bool / Enum
    20.0,                        // 默认值
    1.0,                         // 最小值
    500.0,                       // 最大值
    1.0)                         // 步长
```

规则：

- 最多 **8** 个参数；
- 每个参数 ID 在同一个 descriptor 内必须唯一；
- 客户端会按 min/max 裁剪输入，按 step 显示控件；
- `Bool` 用 `>= 0.5` 表示 true；
- `Enum` 使用数字 index，`min`/`max` 决定可选范围；
- 参数会持久化到 `plugin-indicators.json`，不会因为重启丢失；
- `parameters` 字典只包含 descriptor 声明的参数，但不要假设一定存在，建议提供 fallback。

## 输出

输出用 `IndicatorOutputDescriptor` 声明：

```fsharp
IndicatorOutputDescriptor(
    "average",                // 输出 ID，必须唯一
    "模板均线",                // 图例/设置中的显示名
    "main",                   // pane：main 或自定义副图 ID
    IndicatorPlotKind.Line,   // Line / Histogram / Band
    "#f0b90b",                // 暗色主题默认颜色，可选
    "#a76100",                // 亮色主题默认颜色，可选
    1)                        // Channels，默认 1
```

规则：

- 最多 **16** 个输出；
- `Pane = "main"` 表示叠加在 K 线主图；其他字符串创建副图；
- 除 `main` 外最多 **2 个不同的副图 ID**；相同 pane 的输出共享副图；
- `Channels > 1` 时，一个输出展开成多条曲线；
- `Compute` 返回的数组按输出顺序展开，数组数量和 `sum(Channels)` 必须一致；
- 每个数组长度必须等于 `bars.Count`；
- 颜色必须使用 `#RRGGBB`；留空时使用客户端主题回退色；
- 导入后用户可以在该指标设置窗口中覆盖：可见性、pane（自定义插件）、线型（实线/虚线/点线）、粗细、颜色。
  颜色使用按钮 + 当前色块展示；点击后可选赤/橙/黄/绿/青/蓝/紫等经典色，
  也可以在弹层底部输入 `#RRGGBB` 自定义颜色并预览。

## Compute 契约

```fsharp
member _.Compute(bars, parameters, cancellationToken) = ...
```

- `bars` 按时间升序，字段：`TimeMs / Open / High / Low / Close / Volume`；
- 一次最多 **20,000** 根 bar；
- 输出数组为空或长度不匹配会返回 `LIMIT` 错误；
- 计算超过约 **2 秒**会超时；
- 预热期返回 `Double.NaN`，图表会跳过这些点；
- 必须定期检查 `cancellationToken`，长循环建议每几千根 bar 检查一次；
- 插件应当是纯函数，不要把状态放在全局变量里；
- 不要访问文件、网络、交易接口、UI 或其它进程。

## 导入、安装和配置路径

- 源码导入入口：指标菜单 →“导入指标源码…”；
- 插件 id 来自源码里的 `descriptor.Id`（例如模板的 `user.multi-ema`）；
  安装文件名和 `<dll>.manifest.json` 的 `pluginId` 都取这个值，源文件名不参与
  id 推导，改文件名不会改变插件 id；
- DLL 默认安装到 `~/.local/share/tqsdk/plugins/indicators/`；
- 可用环境变量覆盖：
  - `TQSDK_INDICATOR_PLUGINS`：用户插件目录；
  - `TQSDK_PLUGIN_SETTINGS`：`plugin-indicators.json` 路径；
  - `TQSDK_INDICATOR_COMPILER`：编译进程路径；
  - `TQSDK_INDICATOR_HOST`：指标 host 路径。
- 编译缓存位于 `~/.local/share/tqsdk/cache/indicator-compile/`；
- 也可以绕过源码编译，把预编译 DLL 直接放进插件目录；host 会扫描 `*.dll`；
- 用 C# 等其它 .NET 语言实现时同样走预编译路径，完整示例见
  [`../indicators-csharp/README.md`](../indicators-csharp/README.md)。

卸载：打开该插件指标的“设置”，点击“卸载插件”。内置指标不能卸载，只能关闭显示。

## 修改模板建议

1. 先复制 `IndicatorTemplate.fs`，不要直接覆盖原模板；
2. 修改 namespace、plugin type 名称和 `descriptor.Id`；
3. 修改参数默认值和范围；
4. 修改输出 ID、标题和 pane；
5. 在 `Compute` 中替换 `TemplateMath.sma` 为自己的计算；
6. 用 6 条 EMA 示例 `MultiEma.fs` 参考多参数、多输出的写法；
7. 导入后先看“设置”窗口是否正确生成参数/输出控件，再观察图表曲线。

## 常见错误

| 错误 | 原因 |
|---|---|
| `output shape is invalid` | 返回数组数量不对，或某个数组长度不等于 bar 数量 |
| `too many sub panes` | 输出使用了超过 2 个非 `main` 的 pane ID |
| `duplicate parameter/output id` | 同一 descriptor 内 ID 重复 |
| `timeout` | Compute 超过约 2 秒，或没有检查取消 |
| `ASSEMBLY_LOAD` / compile error | F# 语法错误、缺少程序集或类型没有无参构造函数 |
| 设置窗口没有该参数 | descriptor 未声明，或导入的是旧 DLL；重新导入并重启 host |
| 导入成功但指标菜单里没有 | 旧版本按源文件名写清单 id（如 `MultiEma.dll` 对 `user.multi-ema`），host 会拒绝加载；升级后重新导入一次即可，compiler 会自动清理错名残留 |
| `manifest id ... does not match ...` | 与上一行相同：清单 id 必须等于 `descriptor.Id`；重新导入或手工修正清单 |

## 安全边界

当前实现是**进程级崩溃隔离**，不是安全沙箱。插件以当前用户权限运行，能访问用户可访问的文件和网络。只导入可信源码或 DLL；在正式分发第三方插件前，需要签名 allowlist、OS 沙箱或容器隔离。
