namespace TqSdk.Chart.Core;

public enum ChartDrawingKind
{
    HorizontalLine,
    TrendLine,
    Fibonacci,
    Text,
}

public enum ChartDrawingTool
{
    None,
    HorizontalLine,
    TrendLine,
    Fibonacci,
    Text,
}

/// <summary>
/// A user drawing anchored to two chart points. Horizontal lines use
/// StartPrice only; Fibonacci uses both prices as the 0% and 100% anchors.
/// </summary>
public sealed record ChartDrawing(
    string Id,
    string PaneId,
    ChartDrawingKind Kind,
    int StartIndex,
    double StartPrice,
    int EndIndex,
    double EndPrice,
    string Text = "",
    ChartColor? Color = null,
    double LineWidth = 1.2);
