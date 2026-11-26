using TqSdk.Chart.Core;

namespace TqSdk.Desktop.Tests;

public sealed class TradingDayTests
{
    private static long ChinaMs(int year, int month, int day, int hour, int minute = 0)
    {
        var offset = DateTimeOffset.FromUnixTimeMilliseconds(0).ToOffset(TimeSpan.FromHours(8));
        _ = offset;
        var local = new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));
        return local.ToUnixTimeMilliseconds();
    }

    [Fact]
    public void FridayNightAndWeekendBelongToMonday()
    {
        var fridayNight = TradingDay.Of(ChinaMs(2026, 11, 27, 21, 0));
        var saturdayEarly = TradingDay.Of(ChinaMs(2026, 11, 28, 0, 30));
        var mondayDay = TradingDay.Of(ChinaMs(2026, 11, 30, 9, 0));

        Assert.Equal(new DateOnly(2026, 11, 30), fridayNight);
        Assert.Equal(new DateOnly(2026, 11, 30), saturdayEarly);
        Assert.Equal(new DateOnly(2026, 11, 30), mondayDay);
    }

    [Fact]
    public void WeeknightBelongsToNextCalendarDay()
    {
        Assert.Equal(new DateOnly(2026, 11, 26), TradingDay.Of(ChinaMs(2026, 11, 25, 21, 0)));
        Assert.Equal(new DateOnly(2026, 11, 25), TradingDay.Of(ChinaMs(2026, 11, 25, 0, 30)));
        Assert.Equal(new DateOnly(2026, 11, 25), TradingDay.Of(ChinaMs(2026, 11, 25, 9, 0)));
    }

    [Fact]
    public void LatestSessionIncludesPreviousNight()
    {
        Bar[] bars =
        [
            new(ChinaMs(2026, 11, 26, 9, 0), 100, 101, 99, 100, 1),
            new(ChinaMs(2026, 11, 26, 21, 0), 100, 101, 99, 200, 1),
            new(ChinaMs(2026, 11, 27, 0, 30), 200, 201, 199, 300, 1),
            new(ChinaMs(2026, 11, 27, 9, 0), 300, 301, 299, 400, 1),
        ];

        Assert.Equal(3, TradingDay.LatestSessionBars(bars));
    }

    [Fact]
    public void VwapResetsOnTradingDayBoundary()
    {
        Bar[] bars =
        [
            new(ChinaMs(2026, 11, 25, 9, 0), 100, 100, 100, 100, 1),
            new(ChinaMs(2026, 11, 25, 9, 1), 200, 200, 200, 200, 1),
            new(ChinaMs(2026, 11, 25, 21, 0), 300, 300, 300, 300, 1),
            new(ChinaMs(2026, 11, 26, 9, 0), 400, 400, 400, 400, 1),
            new(ChinaMs(2026, 11, 26, 21, 0), 500, 500, 500, 500, 1),
        ];

        var vwap = TradingDay.BuildVwap(bars);

        Assert.Equal([100d, 150d, 300d, 350d, 500d], vwap);
    }
}
