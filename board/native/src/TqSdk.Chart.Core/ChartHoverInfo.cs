using System.Globalization;

namespace TqSdk.Chart.Core;

/// <summary>
/// 十字光标所在 K 线的 OHLCV 摘要。格式化逻辑与 Skia 绘制解耦，便于单测；
/// 时间使用中国时区，涨跌/振幅以该 K 线前一根有效收盘价为基准。
/// </summary>
public sealed record ChartHoverInfo(string Time, string Ohlc, string Stats, bool IsUp)
{
    public static ChartHoverInfo? Build(ChartScene scene, int index)
    {
        if (index < 0 || index >= scene.Bars.Count) return null;
        var bar = scene.Bars[index];
        if (!bar.IsValid) return null;
        var previous = index > 0 ? scene.Bars[index - 1] : default;
        var baseline = previous.IsValid ? previous.Close : bar.Open;
        var change = baseline > 0 ? (bar.Close - baseline) / baseline * 100 : 0;
        var amplitude = baseline > 0 ? (bar.High - bar.Low) / baseline * 100 : 0;
        var priceFormat = "F" + Math.Clamp(scene.PriceDecimals, 0, 6);
        var time = ChartTimeText.ToChinaTime(bar.TimeMs)
            .ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        var ohlc = $"开 {bar.Open.ToString(priceFormat, CultureInfo.InvariantCulture)}"
                   + $"  高 {bar.High.ToString(priceFormat, CultureInfo.InvariantCulture)}"
                   + $"  低 {bar.Low.ToString(priceFormat, CultureInfo.InvariantCulture)}"
                   + $"  收 {bar.Close.ToString(priceFormat, CultureInfo.InvariantCulture)}";
        var stats = $"涨 {change:+0.00;-0.00;0.00}%"
                    + $"  振幅 {amplitude:0.00}%"
                    + $"  量 {FormatVolume(bar.Volume)}";
        return new ChartHoverInfo(time, ohlc, stats, bar.Close >= baseline);
    }

    private static string FormatVolume(double value)
    {
        var absolute = Math.Abs(value);
        return absolute switch
        {
            >= 100_000_000 => (value / 100_000_000).ToString("0.##", CultureInfo.InvariantCulture) + "亿",
            >= 10_000 => (value / 10_000).ToString("0.#", CultureInfo.InvariantCulture) + "万",
            _ => value.ToString("N0", CultureInfo.InvariantCulture),
        };
    }
}
