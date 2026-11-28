using TqSdk.Indicator.Contracts;

namespace TqSdk.Sample.CSharpIndicator;

/// <summary>
/// 用 C# 实现的第三方指标示例：双 EMA。
/// 插件只做纯计算；安装方式见同目录 README。
/// </summary>
public sealed class CSharpEmaPlugin : IIndicatorPlugin
{
    public IndicatorDescriptor Descriptor { get; } = new(
        "user.csharp-ema",
        "C# 双均线 EMA",
        "1.0.0",
        IndicatorApi.Version,
        [
            new IndicatorParameterDescriptor(
                "period1", "EMA 1 周期", IndicatorParameterKind.Int, 5, 1, 500, 1),
            new IndicatorParameterDescriptor(
                "period2", "EMA 2 周期", IndicatorParameterKind.Int, 20, 1, 500, 1),
        ],
        [
            new IndicatorOutputDescriptor(
                "ema1", "EMA1", "main", IndicatorPlotKind.Line, "#f0b90b", "#a76100"),
            new IndicatorOutputDescriptor(
                "ema2", "EMA2", "main", IndicatorPlotKind.Line, "#53b7ff", "#2563eb"),
        ]);

    public double[][] Compute(
        IReadOnlyList<IndicatorBar> bars,
        IReadOnlyDictionary<string, double> parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return
        [
            Ema(bars, Period(parameters, "period1", 5), cancellationToken),
            Ema(bars, Period(parameters, "period2", 20), cancellationToken),
        ];
    }

    private static int Period(
        IReadOnlyDictionary<string, double> parameters,
        string id,
        int fallback) =>
        parameters.TryGetValue(id, out var value)
            ? Math.Clamp((int)Math.Round(value), 1, 500)
            : fallback;

    private static double[] Ema(
        IReadOnlyList<IndicatorBar> bars,
        int period,
        CancellationToken cancellationToken)
    {
        var result = new double[bars.Count];
        Array.Fill(result, double.NaN);
        if (bars.Count == 0) return result;

        var alpha = 2.0 / (period + 1.0);
        var seed = 0.0;
        var count = 0;
        var ema = 0.0;
        for (var index = 0; index < bars.Count; index++)
        {
            if ((index & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
            var close = bars[index].Close;
            if (count < period)
            {
                seed += close;
                count++;
                if (count == period)
                {
                    ema = seed / period;
                    result[index] = ema;
                }
            }
            else
            {
                ema = close * alpha + ema * (1.0 - alpha);
                result[index] = ema;
            }
        }
        return result;
    }
}
