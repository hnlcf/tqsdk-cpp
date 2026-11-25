namespace TqSdk.Chart.Core;

public readonly record struct ChartRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public bool Contains(double x, double y) =>
        x >= X && x <= Right && y >= Y && y <= Bottom;

    public double CenterY => Y + Height / 2;
}

public readonly record struct PaneLayout(ChartPane Pane, ChartRect Plot, ChartRect PriceAxis);

public sealed record ChartLayoutResult(
    ChartRect PlotArea,
    ChartRect TimeAxis,
    IReadOnlyList<PaneLayout> Panes);

public static class ChartLayoutEngine
{
    public const double PriceAxisWidth = 66;
    public const double TimeAxisHeight = 24;
    public const double LeftPadding = 8;
    public const double TopPadding = 8;
    public const double PaneGap = 3;

    public static ChartLayoutResult Compute(
        double width,
        double height,
        IReadOnlyList<ChartPane> panes)
    {
        var safeWidth = Math.Max(120, width);
        var safeHeight = Math.Max(120, height);
        var plotWidth = Math.Max(20, safeWidth - LeftPadding - PriceAxisWidth);
        var plotBottom = safeHeight - TimeAxisHeight;
        var available = Math.Max(60, plotBottom - TopPadding - PaneGap * Math.Max(0, panes.Count - 1));
        var totalWeight = panes.Count == 0 ? 1 : panes.Sum(pane => Math.Max(0.01, pane.Weight));
        var result = new List<PaneLayout>(panes.Count);
        var y = TopPadding;
        for (var index = 0; index < panes.Count; index++)
        {
            var pane = panes[index];
            var paneHeight = index == panes.Count - 1
                ? Math.Max(20, plotBottom - y)
                : Math.Max(20, available * Math.Max(0.01, pane.Weight) / totalWeight);
            var plot = new ChartRect(LeftPadding, y, plotWidth, paneHeight);
            var axis = new ChartRect(plot.Right, y, PriceAxisWidth, paneHeight);
            result.Add(new PaneLayout(pane, plot, axis));
            y += paneHeight + PaneGap;
        }

        return new ChartLayoutResult(
            new ChartRect(LeftPadding, TopPadding, plotWidth, plotBottom - TopPadding),
            new ChartRect(LeftPadding, plotBottom, plotWidth, TimeAxisHeight),
            result);
    }
}

public readonly record struct PriceRange(double Min, double Max)
{
    public double Span => Max - Min;

    public static PriceRange Padded(double min, double max, double padding = 0.06)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max))
        {
            return new PriceRange(0, 1);
        }
        if (Math.Abs(max - min) < 1e-9)
        {
            var basePadding = Math.Max(0.5, Math.Abs(max) * 0.01);
            return new PriceRange(min - basePadding, max + basePadding);
        }
        var pad = (max - min) * padding;
        return new PriceRange(min - pad, max + pad);
    }
}

public readonly record struct PriceScale(ChartRect Plot, PriceRange Range)
{
    public double PriceToY(double price)
    {
        var span = Math.Max(1e-9, Range.Span);
        return Plot.Y + (Range.Max - price) / span * Plot.Height;
    }

    public double YToPrice(double y)
    {
        var span = Math.Max(1e-9, Range.Span);
        return Range.Max - (y - Plot.Y) / Math.Max(1, Plot.Height) * span;
    }
}
