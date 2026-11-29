namespace TqSdk.Chart.Core;

public enum ChartPaneKind
{
    Main,
    Volume,
    Sub,
}

public enum ChartSeriesKind
{
    Line,
    Histogram,
}

public enum ChartLineStyle
{
    Solid,
    Dashed,
    Dotted,
}

public enum ChartMarkerKind
{
    Buy,
    Sell,
}

/// <summary>主图买卖点标记；BarIndex 对应 ChartScene.Bars 下标。</summary>
public readonly record struct ChartMarker(
    int BarIndex,
    double Price,
    ChartMarkerKind Kind,
    string? Text = null);

public sealed record ChartPane(
    string Id,
    string Title,
    ChartPaneKind Kind = ChartPaneKind.Sub,
    double Weight = 1);

public sealed record ChartSeries(
    string Id,
    string PaneId,
    string Title,
    ChartSeriesKind Kind,
    double[] Values,
    ChartColor Color,
    double LineWidth = 1,
    bool Fill = false)
{
    public ChartLineStyle LineStyle { get; init; } = ChartLineStyle.Solid;
}

public sealed class ChartScene
{
    public string Symbol { get; init; } = "";
    public string PeriodLabel { get; init; } = "";
    /// <summary>K 线周期（纳秒）；日线及以上时间轴显示日期。</summary>
    public long PeriodNs { get; init; }
    /// <summary>分时模式：主图用价格/均价线，不画蜡烛。</summary>
    public bool IsIntraday { get; init; }
    public int PriceDecimals { get; init; } = 2;
    public IReadOnlyList<Bar> Bars { get; init; } = [];
    public IReadOnlyList<ChartPane> Panes { get; init; } =
    [
        new ChartPane("main", "主图", ChartPaneKind.Main, 3),
        new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1),
    ];
    public IReadOnlyList<ChartSeries> Series { get; init; } = [];
    public IReadOnlyList<ChartDrawing> Drawings { get; init; } = [];
    public IReadOnlyList<ChartMarker> Markers { get; init; } = [];

    public ChartPane? FindPane(string id) =>
        Panes.FirstOrDefault(pane => string.Equals(pane.Id, id, StringComparison.Ordinal));
}

public readonly record struct ChartCrosshairSnapshot(
    bool Visible,
    int BarIndex,
    double Price,
    double X,
    double Y);

public readonly record struct ChartRenderMetrics(
    double FrameMilliseconds,
    int TotalBars,
    int VisibleBars,
    int PaneCount);
