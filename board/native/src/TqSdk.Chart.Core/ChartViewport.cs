namespace TqSdk.Chart.Core;

public sealed class ChartViewport
{
    public const double MinimumVisibleBars = 8;
    public const double MaximumVisibleBars = 2_000;

    public double StartIndex { get; set; }
    public double VisibleCount { get; set; } = 160;

    /// <summary>右侧预留的空白 bar 数，避免最新 K 线贴住价格轴。</summary>
    public double RightPaddingBars { get; set; }

    public void FitToEnd(int barCount, double? visibleCount = null, double rightPadding = 0)
    {
        if (visibleCount is > 0)
        {
            VisibleCount = Math.Clamp(visibleCount.Value, MinimumVisibleBars, MaximumVisibleBars);
        }
        RightPaddingBars = Math.Max(0, rightPadding);
        StartIndex = Math.Max(0, barCount - VisibleCount + RightPaddingBars);
        Clamp(barCount);
    }

    public void Clamp(int barCount)
    {
        VisibleCount = Math.Clamp(VisibleCount, MinimumVisibleBars, MaximumVisibleBars);
        if (barCount <= 0)
        {
            StartIndex = 0;
            return;
        }
        var maxStart = Math.Max(0, barCount - VisibleCount + RightPaddingBars);
        StartIndex = Math.Clamp(StartIndex, 0, maxStart);
    }

    public (int Start, int End) VisibleRange(int barCount, int overscan = 1)
    {
        if (barCount <= 0) return (0, 0);
        var start = Math.Max(0, (int)Math.Floor(StartIndex) - overscan);
        var end = Math.Min(barCount, (int)Math.Ceiling(StartIndex + VisibleCount) + overscan);
        return (start, Math.Max(start, end));
    }

    public double IndexToX(double index, double left, double width) =>
        left + (index - StartIndex) / VisibleCount * width;

    public double XToIndex(double x, double left, double width) =>
        StartIndex + (x - left) / Math.Max(1, width) * VisibleCount;

    public void ZoomAt(double anchorX, double left, double width, double factor, int barCount)
    {
        var anchorIndex = XToIndex(anchorX, left, width);
        var nextCount = Math.Clamp(VisibleCount * factor, MinimumVisibleBars, MaximumVisibleBars);
        var ratio = (anchorX - left) / Math.Max(1, width);
        StartIndex = anchorIndex - ratio * nextCount;
        VisibleCount = nextCount;
        Clamp(barCount);
    }

    public void PanPixels(double deltaX, double width, int barCount)
    {
        StartIndex -= deltaX / Math.Max(1, width) * VisibleCount;
        Clamp(barCount);
    }
}

public readonly record struct ChartViewportSnapshot(double StartIndex, double VisibleCount)
{
    public (int Start, int End) VisibleRange(int barCount, int overscan = 1)
    {
        if (barCount <= 0) return (0, 0);
        var start = Math.Max(0, (int)Math.Floor(StartIndex) - overscan);
        var end = Math.Min(barCount, (int)Math.Ceiling(StartIndex + VisibleCount) + overscan);
        return (start, Math.Max(start, end));
    }

    public double IndexToX(double index, double left, double width) =>
        left + (index - StartIndex) / VisibleCount * width;

    public double XToIndex(double x, double left, double width) =>
        StartIndex + (x - left) / Math.Max(1, width) * VisibleCount;
}
