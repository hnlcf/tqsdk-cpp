namespace TqSdk.MarketData;

/// <summary>
/// Broad China futures session clock used for client cache freshness. It is
/// intentionally exchange-agnostic until the trading-calendar service lands:
/// 09:00–10:15, 10:30–11:30, 13:30–15:00 and 21:00–02:30 Asia/Shanghai.
/// </summary>
public static class TradingSession
{
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public static bool IsOpen(DateTimeOffset utcNow)
    {
        var china = utcNow.ToOffset(ChinaOffset);
        if (china.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var time = china.TimeOfDay;
        return (time >= TimeSpan.FromHours(21))
            || (time <= TimeSpan.FromHours(2.5))
            || (time >= TimeSpan.FromHours(9) && time <= TimeSpan.FromHours(10.25))
            || (time >= TimeSpan.FromHours(10.5) && time <= TimeSpan.FromHours(11.5))
            || (time >= TimeSpan.FromHours(13.5) && time <= TimeSpan.FromHours(15));
    }
}
