using TqSdk.Chart.Core;

namespace TqSdk.Chart.Core.Tests;

public sealed class ChartMathTests
{
    private static readonly Bar[] Bars =
    [
        new(1_760_000_000_000, 100, 102, 99, 101, 10),
        new(1_760_000_060_000, 101, 104, 100, 103, 20),
        new(1_760_000_120_000, 103, 105, 101, 102, 30),
        new(1_760_000_180_000, 102, 103, 98, 99, 40),
    ];

    [Fact]
    public void LayoutSplitsPanesAndReservesAxes()
    {
        var panes = new[]
        {
            new ChartPane("main", "主图", ChartPaneKind.Main, 3),
            new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1),
            new ChartPane("sub", "指标", ChartPaneKind.Sub, 1),
        };

        var layout = ChartLayoutEngine.Compute(1_200, 800, panes);

        Assert.Equal(3, layout.Panes.Count);
        Assert.True(layout.Panes[0].Plot.Height > layout.Panes[1].Plot.Height);
        Assert.True(layout.Panes[0].Plot.Bottom <= layout.Panes[1].Plot.Y);
        Assert.Equal(ChartLayoutEngine.PriceAxisWidth, layout.Panes[0].PriceAxis.Width);
        Assert.Equal(ChartLayoutEngine.TimeAxisHeight, layout.TimeAxis.Height);
    }

    [Fact]
    public void PriceRangeIncludesBarsSeriesAndVolume()
    {
        var scene = new ChartScene
        {
            Bars = Bars,
            Panes =
            [
                new ChartPane("main", "主图", ChartPaneKind.Main, 3),
                new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1),
                new ChartPane("sub", "指标", ChartPaneKind.Sub, 1),
            ],
            Series =
            [
                new ChartSeries("ma", "sub", "MA", ChartSeriesKind.Line, [100, 101, 102, 110], ChartColor.FromHex("#ffffff")),
            ],
        };
        var viewport = new ChartViewportSnapshot(0, 4);

        var main = ChartRangeCalculator.ForPane(scene, viewport, new PaneLayout(scene.Panes[0], new ChartRect(0, 0, 100, 100), new ChartRect(100, 0, 66, 100)));
        var volume = ChartRangeCalculator.ForPane(scene, viewport, new PaneLayout(scene.Panes[1], new ChartRect(0, 100, 100, 50), new ChartRect(100, 100, 66, 50)));
        var sub = ChartRangeCalculator.ForPane(scene, viewport, new PaneLayout(scene.Panes[2], new ChartRect(0, 150, 100, 50), new ChartRect(100, 150, 66, 50)));

        Assert.True(main.Min < 98 && main.Max > 105);
        Assert.True(volume.Max >= 40);
        Assert.True(sub.Max > 110);
    }

    [Fact]
    public void NiceTicksProduceAscendingRoundedTicks()
    {
        var ticks = TickMath.NiceTicks(97.3, 104.8, 5);

        Assert.NotEmpty(ticks);
        Assert.Equal(ticks.OrderBy(value => value), ticks);
        Assert.All(ticks, value => Assert.InRange(value, 97.3, 104.8));
    }

    [Fact]
    public void TimestampFormattingUsesChinaTime()
    {
        var text = ChartTimeText.DateTime(1_760_000_000_000);
        Assert.Matches(@"^2025-10-09 16:53:20$", text);
    }

    [Fact]
    public void DateAxisFormattingUsesDateInsteadOfMidnightTime()
    {
        Assert.Equal("10-09", ChartTimeText.Date(1_760_000_000_000));
        Assert.Equal("2025-10", ChartTimeText.Date(1_760_000_000_000, "yyyy-MM"));
    }
}
