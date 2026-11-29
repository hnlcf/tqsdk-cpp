using TqSdk.Desktop;
using TqSdk.Strategy.Contracts;

namespace TqSdk.Desktop.Tests;

public sealed class StrategyChartWindowTests
{
    [Fact]
    public void CompletedBacktestKeepsFullRange()
    {
        var source = Bars(1_917);

        var selected = StrategyChartWindow.Select(source, showFullHistory: true);

        Assert.Equal(1_917, selected.Count);
        Assert.Equal(source[0].TimeMs, selected[0].TimeMs);
        Assert.Equal(source[^1].TimeMs, selected[^1].TimeMs);
    }

    [Fact]
    public void RunningBacktestUsesOnlyRecentWindow()
    {
        var source = Bars(1_917);

        var selected = StrategyChartWindow.Select(source, showFullHistory: false);

        Assert.Equal(StrategyChartWindow.RunningWindowBars, selected.Count);
        Assert.Equal(source[^StrategyChartWindow.RunningWindowBars].TimeMs, selected[0].TimeMs);
        Assert.Equal(source[^1].TimeMs, selected[^1].TimeMs);
    }

    [Fact]
    public void ShortHistoryIsNotModified()
    {
        var source = Bars(120);

        var selected = StrategyChartWindow.Select(source, showFullHistory: false);

        Assert.Same(source, selected);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1_000_000, 10)]
    [InlineData(5_050_000, 51)]
    [InlineData(99_999_999, 99)]
    public void NearestIndexFindsFirstBarAtOrAfterTime(long timeMs, int expected)
    {
        var bars = Bars(100);

        Assert.Equal(expected, StrategyChartWindow.NearestIndex(bars, timeMs));
    }

    [Fact]
    public void NearestIndexHandlesEmptyAndAfterLast()
    {
        Assert.Equal(-1, StrategyChartWindow.NearestIndex([], 1));
        var bars = Bars(5);
        Assert.Equal(4, StrategyChartWindow.NearestIndex(bars, long.MaxValue));
    }

    private static IReadOnlyList<StrategyBar> Bars(int count) =>
        Enumerable.Range(0, count)
            .Select(index => new StrategyBar(
                index * 100_000L,
                3_800 + index,
                3_810 + index,
                3_790 + index,
                3_805 + index,
                1_000))
            .ToArray();
}
