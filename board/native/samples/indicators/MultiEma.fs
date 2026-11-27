// 多均线 EMA 第三方指标模板
//
// 使用方式：
//   1. 修改 namespace / 插件 id / 参数默认值 / 输出颜色；
//   2. 在客户端指标菜单选择“导入指标源码…”，选择本文件；
//   3. 客户端会用 FSharp.Compiler.Service 编译并安装 DLL；
//   4. 在指标菜单的插件项右侧点击“设置”调整参数和输出样式。
//
// 约束：
//   - 只做纯计算，不访问文件、网络、交易或 UI；
//   - 输出数组长度必须等于 bars.Count；
//   - 预热期返回 Double.NaN；
//   - 参数通过 Descriptor 声明，客户端会按 min/max 校验。
namespace UserIndicators

open System
open System.Collections.Generic
open System.Threading
open TqSdk.Indicator.Contracts

module private EmaMath =
    let calculate (period: int) (values: float[]) =
        let result = Array.create values.Length Double.NaN
        let period = max 1 period

        if values.Length = 0 then
            result
        else
            let alpha = 2.0 / (float period + 1.0)
            let mutable seed = 0.0
            let mutable count = 0
            let mutable ema = 0.0

            for index in 0 .. values.Length - 1 do
                let value = values.[index]

                if count < period then
                    seed <- seed + value
                    count <- count + 1

                    if count = period then
                        ema <- seed / float period
                        result.[index] <- ema
                else
                    ema <- value * alpha + ema * (1.0 - alpha)
                    result.[index] <- ema

            result

type MultiEmaPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "user.multi-ema",
            "多均线 EMA",
            "1.0.0",
            IndicatorApi.Version,
            [| IndicatorParameterDescriptor("period1", "EMA 1 周期", IndicatorParameterKind.Int, 5, 1, 500, 1)
               IndicatorParameterDescriptor("period2", "EMA 2 周期", IndicatorParameterKind.Int, 10, 1, 500, 1)
               IndicatorParameterDescriptor("period3", "EMA 3 周期", IndicatorParameterKind.Int, 20, 1, 500, 1)
               IndicatorParameterDescriptor("period4", "EMA 4 周期", IndicatorParameterKind.Int, 60, 1, 500, 1)
               IndicatorParameterDescriptor("period5", "EMA 5 周期", IndicatorParameterKind.Int, 120, 1, 500, 1)
               IndicatorParameterDescriptor("period6", "EMA 6 周期", IndicatorParameterKind.Int, 200, 1, 500, 1)

               |],
            [| IndicatorOutputDescriptor("ema1", "EMA1", "main", IndicatorPlotKind.Line, "#f0b90b", "#a76100")
               IndicatorOutputDescriptor("ema2", "EMA2", "main", IndicatorPlotKind.Line, "#53b7ff", "#2563eb")
               IndicatorOutputDescriptor("ema3", "EMA3", "main", IndicatorPlotKind.Line, "#a78bfa", "#7c3aed")
               IndicatorOutputDescriptor("ema4", "EMA4", "main", IndicatorPlotKind.Line, "#00c2a8", "#007f70")
               IndicatorOutputDescriptor("ema5", "EMA5", "main", IndicatorPlotKind.Line, "#9f9d9d", "#727272")
               IndicatorOutputDescriptor("ema6", "EMA6", "main", IndicatorPlotKind.Line, "#f64a15", "#c20d00") |]
        )

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor

        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let closes = Array.init bars.Count (fun index -> bars.[index].Close)

            let period key fallback =
                if parameters.ContainsKey key then
                    int (Math.Round parameters.[key])
                else
                    fallback

            let p1 = period "period1" 5
            let p2 = period "period2" 10
            let p3 = period "period3" 20
            let p4 = period "period4" 60
            let p5 = period "period5" 120
            let p6 = period "period6" 200

            [| EmaMath.calculate p1 closes
               EmaMath.calculate p2 closes
               EmaMath.calculate p3 closes
               EmaMath.calculate p4 closes
               EmaMath.calculate p5 closes
               EmaMath.calculate p6 closes |]
