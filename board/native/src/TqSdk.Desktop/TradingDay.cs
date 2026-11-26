using TqSdk.Chart.Core;

namespace TqSdk.Desktop;

/// <summary>
/// 中国期货交易日的近似归属：夜盘 20:00 之后及次日凌晨 03:00 之前归入下一
/// 交易日；周末顺延到周一。节假日仍由行情时间戳/交易日历决定，这里是客户端
/// 分组用的保守规则，不用于结算。
/// </summary>
internal static class TradingDay
{
    private static readonly TimeSpan NightStart = TimeSpan.FromHours(20);
    private static readonly TimeSpan NightEnd = TimeSpan.FromHours(3);

    public static DateOnly Of(long timeMs)
    {
        var local = ChartTimeText.ToChinaTime(timeMs);
        var date = DateOnly.FromDateTime(local.DateTime);
        if (local.TimeOfDay >= NightStart) date = date.AddDays(1);
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            date = date.AddDays(1);
        }
        return date;
    }

    /// <summary>最新交易日的 bar 数；用于分时初始可见范围。</summary>
    public static int LatestSessionBars(IReadOnlyList<Bar> bars)
    {
        if (bars.Count == 0) return 0;
        var latest = Of(bars[^1].TimeMs);
        var count = 0;
        for (var index = bars.Count - 1; index >= 0; index--)
        {
            if (Of(bars[index].TimeMs) != latest) break;
            count++;
        }
        return count;
    }

    /// <summary>按交易日重置的成交量加权均价。</summary>
    public static double[] BuildVwap(IReadOnlyList<Bar> bars)
    {
        var result = new double[bars.Count];
        var day = default(DateOnly);
        var amount = 0d;
        var volume = 0d;
        for (var index = 0; index < bars.Count; index++)
        {
            var bar = bars[index];
            var current = Of(bar.TimeMs);
            if (index == 0 || current != day)
            {
                day = current;
                amount = 0;
                volume = 0;
            }
            var sample = bar.Close > 0 ? bar.Close : bar.Open;
            amount += sample * Math.Max(0, bar.Volume);
            volume += Math.Max(0, bar.Volume);
            result[index] = volume > 0 ? amount / volume : sample;
        }
        return result;
    }
}
