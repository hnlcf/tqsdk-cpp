using TqSdk.Contracts;
using TqSdk.Desktop;

namespace TqSdk.Desktop.Tests;

public sealed class StrategyBacktestHistoryTests
{
    [Fact]
    public async Task LoadsAllServerCappedPagesAndForwardsNanosecondCursor()
    {
        var baseMs = new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero)
            .ToUnixTimeMilliseconds();
        var all = Enumerable.Range(0, 12)
            .Select(index => new KlineBarDto
            {
                DateTime = TqTime.ToNanoseconds(baseMs + index * 86_400_000L),
                Open = 100 + index,
                High = 101 + index,
                Low = 99 + index,
                Close = 100.5 + index,
                Volume = 1_000 + index,
            })
            .ToArray();
        var cursors = new List<long?>();
        var requestedLimits = new List<int>();

        var bars = await StrategyBacktestHistory.LoadAsync(
            "KQ.i@DCE.a",
            86_400_000_000_000,
            baseMs + 2 * 86_400_000L,
            baseMs + 10 * 86_400_000L,
            100,
            (_, _, limit, beforeNs, _) =>
            {
                requestedLimits.Add(limit);
                cursors.Add(beforeNs);
                var page = beforeNs is null
                    ? all
                    : all.Where(bar => TqTime.ToMilliseconds(bar.DateTime) <
                                       TqTime.ToMilliseconds(beforeNs.Value)).ToArray();
                return Task.FromResult<IReadOnlyList<KlineBarDto>>(page.TakeLast(3).ToArray());
            },
            CancellationToken.None);

        Assert.Equal(9, bars.Count);
        Assert.Equal(baseMs + 2 * 86_400_000L, bars[0].TimeMs);
        Assert.Equal(baseMs + 10 * 86_400_000L, bars[^1].TimeMs);
        Assert.True(cursors.Count > 1);
        Assert.All(cursors, cursor => Assert.True(cursor is null or > 0));
        Assert.Equal(
            TqTime.ToNanoseconds(baseMs + 10 * 86_400_000L + 1),
            cursors[0]);
        Assert.All(requestedLimits, limit => Assert.InRange(limit, 1, 2_000));
    }

    [Fact]
    public async Task CapsOldestBarsWhenNoStartIsConfigured()
    {
        var baseMs = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            .ToUnixTimeMilliseconds();
        var all = Enumerable.Range(0, 12)
            .Select(index => new KlineBarDto
            {
                DateTime = TqTime.ToNanoseconds(baseMs + index * 60_000L),
                Open = 100,
                High = 101,
                Low = 99,
                Close = 100,
                Volume = 1,
            })
            .ToArray();

        var bars = await StrategyBacktestHistory.LoadAsync(
            "SHFE.rb2701",
            60_000_000_000,
            null,
            null,
            5,
            (_, _, _, beforeNs, _) =>
            {
                var page = beforeNs is null
                    ? all
                    : all.Where(bar => TqTime.ToMilliseconds(bar.DateTime) <
                                       TqTime.ToMilliseconds(beforeNs.Value)).ToArray();
                return Task.FromResult<IReadOnlyList<KlineBarDto>>(page.TakeLast(3).ToArray());
            },
            CancellationToken.None);

        Assert.Equal(5, bars.Count);
        Assert.Equal(baseMs + 7 * 60_000L, bars[0].TimeMs);
        Assert.Equal(baseMs + 11 * 60_000L, bars[^1].TimeMs);
    }
}
