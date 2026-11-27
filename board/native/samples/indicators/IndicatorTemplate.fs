// ============================================================================
// TqSdk 通用指标插件模板
// ============================================================================
//
// 这个文件可以直接导入并运行，也可以复制后改造成自己的指标。
// 导入入口：客户端指标菜单 -> “导入指标源码…” -> 选择本文件。
//
// 命名约定：
//   - 文件名会成为安装 DLL 的文件名（例如 IndicatorTemplate.fs -> IndicatorTemplate.dll）；
//   - descriptor.Id 是设置、host 和图表使用的稳定唯一 ID，建议使用 "user.xxx"；
//   - namespace / type 名称可以随插件修改。
//
// 最小改动流程：
//   1. 修改 descriptor 的 Id / Name / Version；
//   2. 修改 Parameters，声明用户可以配置的输入；
//   3. 修改 Outputs，声明输出通道和默认样式；
//   4. 在 Compute 中把输入 bars/parameters 变成输出数组；
//   5. 导入客户端，在该指标行右侧点击“设置”继续调参和样式。
//
// 计算约束：
//   - Compute 必须返回 double[][]，数组数量必须等于所有 Output.Channels 之和；
//   - 每个数组长度必须等于 bars.Count；
//   - 预热期使用 Double.NaN；
//   - 不访问文件、网络、交易、UI；host 会设置计算超时；
//   - 不要修改 bars/parameters，不要把状态保存在全局变量中。
// ============================================================================

namespace UserIndicators

open System
open System.Collections.Generic
open System.Threading
open TqSdk.Indicator.Contracts

/// 模板自带一个简单 SMA 数学实现，方便复制后替换。
module private TemplateMath =
    let sma (period: int) (values: float[]) =
        let result = Array.create values.Length Double.NaN
        let period = max 1 period
        if values.Length = 0 then
            result
        else
            let mutable sum = 0.0
            for index in 0 .. values.Length - 1 do
                sum <- sum + values.[index]
                if index >= period then sum <- sum - values.[index - period]
                if index >= period - 1 then result.[index] <- sum / float period
            result

/// 插件入口：必须有一个无参构造函数，并实现 IIndicatorPlugin。
/// 客户端/host 会通过反射创建该类型。
type IndicatorTemplatePlugin() =
    // ---------------------------------------------------------------------
    // 1. 描述输入参数
    // ---------------------------------------------------------------------
    // 参数会出现在该指标的“设置”窗口里。
    // 当前支持 Int / Float / Bool / Enum；Enum 使用数值 index，范围由 Min/Max 决定。
    // 最多 8 个参数。
    let parameters =
        [|
            IndicatorParameterDescriptor(
                "period",                 // 参数 ID（settings JSON 的 key）
                "计算周期",               // UI 标签
                IndicatorParameterKind.Int,
                20.0,                     // 默认值
                1.0,                      // 最小值
                500.0,                    // 最大值
                1.0)                      // 步长
            IndicatorParameterDescriptor(
                "multiplier", "数值倍数", IndicatorParameterKind.Float,
                1.0, 0.1, 10.0, 0.1)
        |]

    // ---------------------------------------------------------------------
    // 2. 描述输出
    // ---------------------------------------------------------------------
    // Pane:
    //   "main" 表示叠加在 K 线主图；
    //   其他字符串会创建副图，最多 2 个副图；相同 Pane 的输出共享一个副图。
    // Plot: Line / Histogram / Band。
    // ColorDark / ColorLight 是可选的默认颜色，用户可以在输出设置里覆盖。
    // Channels 表示一个输出包含几条曲线，默认 1；总输出数组数 = Channels 之和。
    // 最多 16 个输出。
    let outputs =
        [|
            IndicatorOutputDescriptor(
                "average", "模板均线", "main",
                IndicatorPlotKind.Line,
                "#f0b90b", "#a76100")
            IndicatorOutputDescriptor(
                "oscillator", "模板振荡", "template.sub",
                IndicatorPlotKind.Line,
                "#53b7ff", "#2563eb")
        |]

    let descriptor =
        IndicatorDescriptor(
            "user.template",          // 稳定唯一 ID，建议加自己的前缀
            "指标模板",                // 显示名称
            "1.0.0",                  // 插件版本
            IndicatorApi.Version,
            parameters,
            outputs)

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor

        // -----------------------------------------------------------------
        // 3. 实现计算
        // -----------------------------------------------------------------
        // bars 按时间升序；parameters 只包含 descriptor 声明的参数。
        // 返回数组顺序必须与 outputs 展开顺序一致：
        //   [average, oscillator] 对应两个 Channels=1 的输出。
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            if bars.Count = 0 then
                [| Array.empty<float>; Array.empty<float> |]
            else
                let closes = Array.init bars.Count (fun index -> bars.[index].Close)
                let period =
                    if parameters.ContainsKey "period"
                    then int (Math.Round parameters.["period"])
                    else 20
                let multiplier =
                    if parameters.ContainsKey "multiplier"
                    then parameters.["multiplier"]
                    else 1.0
                // 预热期返回 NaN，图表会自动跳过。
                let average = TemplateMath.sma period closes
                let oscillator =
                    Array.init closes.Length (fun index ->
                        if Double.IsNaN average.[index] then Double.NaN
                        else (closes.[index] - average.[index]) * multiplier)
                if bars.Count > 4096 then cancellationToken.ThrowIfCancellationRequested()
                [| average; oscillator |]
