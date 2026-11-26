using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TqSdk.Desktop;

/// <summary>选中期权组合的到期收益曲线（每 1 手，乘数按 10 估算）。</summary>
internal sealed class OptionPayoffControl : Control
{
    private const double Multiplier = 10;
    private readonly List<(OptionRow Row, bool IsCall)> _legs = [];
    private double _spot;

    public void SetData(IReadOnlyList<(OptionRow Row, bool IsCall)> legs, double spot)
    {
        _legs.Clear();
        _legs.AddRange(legs);
        _spot = spot;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        context.FillRectangle(AppTheme.Panel, bounds);
        if (bounds.Width < 40 || bounds.Height < 30) return;

        var spot = _spot > 0
            ? _spot
            : _legs.Count > 0 ? _legs.Average(leg => leg.Row.Strike) : 0;
        if (spot <= 0) return;

        var strikes = _legs.Select(leg => leg.Row.Strike).Where(value => value > 0).ToArray();
        var low = Math.Min(spot * 0.75, strikes.Length > 0 ? strikes.Min() * 0.85 : spot * 0.75);
        var high = Math.Max(spot * 1.25, strikes.Length > 0 ? strikes.Max() * 1.15 : spot * 1.25);
        if (high - low < spot * 0.1) high = low + spot * 0.1;
        var values = new double[121];
        var min = 0d;
        var max = 0d;
        for (var index = 0; index < values.Length; index++)
        {
            var underlying = low + (high - low) * index / (values.Length - 1);
            var profit = 0d;
            foreach (var (row, isCall) in _legs)
            {
                var intrinsic = isCall
                    ? Math.Max(underlying - row.Strike, 0)
                    : Math.Max(row.Strike - underlying, 0);
                profit += (intrinsic - Premium(row)) * Multiplier;
            }
            values[index] = profit;
            min = Math.Min(min, profit);
            max = Math.Max(max, profit);
        }
        if (max - min < 1) max = min + 1;
        var padding = (max - min) * 0.12;
        min -= padding;
        max += padding;

        double X(double underlying) => (underlying - low) / (high - low) * (bounds.Width - 20) + 10;
        double Y(double profit) => bounds.Height - 12
            - (profit - min) / (max - min) * (bounds.Height - 24);

        var gridPen = new Pen(AppTheme.Border, 1);
        var zeroPen = new Pen(AppTheme.Muted, 1, dashStyle: DashStyle.Dash);
        var spotPen = new Pen(AppTheme.Gold, 1, dashStyle: DashStyle.Dash);
        var curvePen = new Pen(AppTheme.Up, 1.6);
        for (var step = 1; step < 4; step++)
        {
            var x = bounds.Width * step / 4;
            context.DrawLine(gridPen, new Point(x, 4), new Point(x, bounds.Height - 4));
        }
        context.DrawLine(gridPen, new Point(8, 4), new Point(8, bounds.Height - 8));
        context.DrawLine(zeroPen, new Point(8, Y(0)), new Point(bounds.Width - 8, Y(0)));
        context.DrawLine(spotPen, new Point(X(spot), 4), new Point(X(spot), bounds.Height - 8));

        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(X(low), Y(values[0])), isFilled: false);
            for (var index = 1; index < values.Length; index++)
            {
                path.LineTo(new Point(X(low + (high - low) * index / (values.Length - 1)), Y(values[index])));
            }
            path.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, curvePen, geometry);
    }

    private static double Premium(OptionRow row) =>
        double.TryParse(row.Last, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
}
