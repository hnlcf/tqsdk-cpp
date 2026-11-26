using TqSdk.Chart.Core;

namespace TqSdk.Chart.Core.Tests;

public sealed class ChartViewportTests
{
    [Fact]
    public void FitToEndShowsRequestedBarsAndClampsToData()
    {
        var viewport = new ChartViewport();
        viewport.FitToEnd(1_000, 120);

        Assert.Equal(880, viewport.StartIndex);
        Assert.Equal(120, viewport.VisibleCount);
        Assert.Equal((879, 1_000), viewport.VisibleRange(1_000));
    }

    [Fact]
    public void ZoomKeepsAnchorIndexStable()
    {
        var viewport = new ChartViewport { StartIndex = 500, VisibleCount = 200 };
        const double anchorX = 300;
        const double left = 0;
        const double width = 600;
        var anchorBefore = viewport.XToIndex(anchorX, left, width);

        viewport.ZoomAt(anchorX, left, width, 0.5, 2_000);

        Assert.Equal(100, viewport.VisibleCount);
        Assert.InRange(viewport.XToIndex(anchorX, left, width), anchorBefore - 0.001, anchorBefore + 0.001);
    }

    [Fact]
    public void PanAndClampDoNotLeaveTheDataRange()
    {
        var viewport = new ChartViewport { StartIndex = 0, VisibleCount = 100 };
        viewport.PanPixels(5_000, 600, 1_000);
        Assert.Equal(0, viewport.StartIndex);

        viewport.PanPixels(-50_000, 600, 1_000);
        Assert.Equal(900, viewport.StartIndex);
    }

    [Fact]
    public void FitToEndCanReserveRightPadding()
    {
        var viewport = new ChartViewport();
        viewport.FitToEnd(1_000, 120, 6);
        Assert.Equal(886, viewport.StartIndex);
        Assert.Equal(6, viewport.RightPaddingBars);
    }
}
