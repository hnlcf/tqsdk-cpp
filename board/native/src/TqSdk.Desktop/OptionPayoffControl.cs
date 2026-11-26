using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>收益曲线中的一条腿：期权行、方向与手数。</summary>
internal sealed class PayoffLeg
{
    public PayoffLeg(OptionRow row, bool isCall, bool isLong = true, int quantity = 1)
    {
        Row = row;
        IsCall = isCall;
        IsLong = isLong;
        Quantity = quantity;
    }

    public OptionRow Row { get; }
    public bool IsCall { get; }
    /// <summary>true=买入（多头），false=卖出（空头）。</summary>
    public bool IsLong { get; }

    private int _quantity = 1;
    public int Quantity
    {
        get => _quantity;
        set => _quantity = Math.Clamp(value, 1, 999);
    }
}

/// <summary>
/// 选中期权组合的收益曲线：蓝色实线为到期损益，金色虚线为按 IV/剩余天数
/// 估值的当前曲线。支持数量、横纵坐标、现价线、盈亏平衡点与十字线读数。
/// </summary>
internal sealed class OptionPayoffControl : Control
{
    /// <summary>主题切换后的重绘次数，供自检验证。</summary>
    public int ThemeRefreshes { get; private set; }

    /// <summary>主题切换后重绘（颜色来自 AppTheme 的可变画刷）。</summary>
    public void RefreshTheme()
    {
        ThemeRefreshes++;
        InvalidateVisual();
    }

    private const double Multiplier = 10;
    private const double Rate = 0.02;
    private readonly List<PayoffLeg> _legs = [];
    private double _spot;
    private double _rangePct = 20;
    private double _ivPct = 20;
    private double _days = 30;
    private Point? _hover;
    private (double Low, double High, double Min, double Max, double[] Underlying,
        double[] Current, double[] Expiry) _curve;

    public OptionPayoffControl()
    {
        PointerMoved += (_, args) =>
        {
            _hover = args.GetPosition(this);
            InvalidateVisual();
        };
        PointerExited += (_, _) =>
        {
            _hover = null;
            InvalidateVisual();
        };
    }

    public void SetData(
        IReadOnlyList<PayoffLeg> legs,
        double spot,
        double rangePct,
        double ivPct,
        double days)
    {
        _legs.Clear();
        _legs.AddRange(legs);
        _spot = spot;
        _rangePct = Math.Clamp(rangePct, 5, 80);
        _ivPct = Math.Clamp(ivPct, 1, 500);
        _days = Math.Clamp(days, 0, 3650);
        RebuildCurve();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        context.FillRectangle(AppTheme.ChartBackground, bounds);
        if (bounds.Width < 120 || bounds.Height < 80) return;
        if (_legs.Count == 0 || _spot <= 0)
        {
            Text(context, "勾选买入/卖出 CALL、PUT 查看收益曲线", 14, bounds.Height / 2 - 6, AppTheme.Muted, UiTokens.Fonts.Label);
            return;
        }

        const double left = 52, right = 38, top = 22, bottom = 30;
        var width = Math.Max(1, bounds.Width - left - right);
        var height = Math.Max(1, bounds.Height - top - bottom);
        var curve = _curve;
        double X(double value) => left + (value - curve.Low) / (curve.High - curve.Low) * width;
        double Y(double value) => top + (curve.Max - value) / (curve.Max - curve.Min) * height;
        var gridPen = new Pen(AppTheme.Border, 1);
        var axisPen = new Pen(AppTheme.Muted, 1);
        var zeroPen = new Pen(AppTheme.BorderStrong, 1.2);
        var expiryPen = new Pen(AppTheme.Accent, 1.9);
        var currentPen = new Pen(AppTheme.Gold, 1.6, dashStyle: DashStyle.Dash);
        var maxLossPen = new Pen(AppTheme.Up, 1, dashStyle: DashStyle.Dash);
        var spotPen = new Pen(AppTheme.Down, 1, dashStyle: DashStyle.Dash);

        // 横纵网格与刻度。
        for (var step = 0; step <= 4; step++)
        {
            var value = curve.Low + (curve.High - curve.Low) * step / 4;
            var x = X(value);
            context.DrawLine(gridPen, new Point(x, top), new Point(x, top + height));
            DrawCentered(context, value.ToString(value >= 1000 ? "N0" : "0.##"), x, top + height + 4, AppTheme.Muted, 11, left, left + width);
            if (step == 0) continue;
            var profit = curve.Min + (curve.Max - curve.Min) * step / 4;
            var y = Y(profit);
            context.DrawLine(gridPen, new Point(left, y), new Point(left + width, y));
            // 零轴已单独标注，跳过与零线重合的刻度文字。
            if (Math.Abs(profit) < (curve.Max - curve.Min) * 0.05) continue;
            Text(context, Compact(profit), 4, Math.Clamp(y - 7, top - 14, top + height - 12), AppTheme.Muted, UiTokens.Fonts.Micro);
        }
        context.DrawLine(axisPen, new Point(left, top), new Point(left, top + height));
        context.DrawLine(axisPen, new Point(left, top + height), new Point(left + width, top + height));
        context.DrawLine(zeroPen, new Point(left, Y(0)), new Point(left + width, Y(0)));
        Text(context, "0", 4, Y(0) - 7, AppTheme.Muted, UiTokens.Fonts.Micro);

        // 最大亏损：横线与纵轴标注（仅当组合存在亏损区间）。
        if (curve.Min < -1e-9)
        {
            var lossY = Y(curve.Min);
            context.DrawLine(maxLossPen, new Point(left, lossY), new Point(left + width, lossY));
            // 纵轴直接给出最大亏损值，并在线上方标注含义，避免文字压住曲线。
            Text(context, Compact(curve.Min), 4,
                Math.Clamp(lossY - 7, top + 2, top + height - 12), AppTheme.Up, UiTokens.Fonts.Micro);
            var lossTag = "最大亏损";
            var tagWidth = MeasureText(lossTag, UiTokens.Fonts.Micro);
            Text(context, lossTag, left + width - tagWidth - 2,
                Math.Max(top + 2, lossY - 15), AppTheme.Up, UiTokens.Fonts.Micro);
        }

        // 到期损益（蓝色实线）与当前估值（金色虚线）。
        context.DrawGeometry(null, expiryPen, BuildGeometry(curve.Underlying, curve.Expiry, X, Y));
        context.DrawGeometry(null, currentPen, BuildGeometry(curve.Underlying, curve.Current, X, Y));

        // 现价与盈亏平衡点。
        var spotX = X(_spot);
        context.DrawLine(spotPen, new Point(spotX, top), new Point(spotX, top + height));
        Text(context, $"现价 {_spot:0.##}", Math.Clamp(spotX + 3, left + 2, left + width - 62), top - 14, AppTheme.Down, UiTokens.Fonts.Micro);
        var zeroY = Y(0);
        var breakevenLabels = new List<double>();
        for (var index = 1; index < curve.Expiry.Length; index++)
        {
            var previous = curve.Expiry[index - 1];
            var current = curve.Expiry[index];
            if (previous == 0 || previous * current > 0) continue;
            var ratio = Math.Abs(previous) / (Math.Abs(previous) + Math.Abs(current));
            var breakeven = curve.Underlying[index - 1]
                            + (curve.Underlying[index] - curve.Underlying[index - 1]) * ratio;
            var x = X(breakeven);
            context.DrawEllipse(AppTheme.Accent, null, new Point(x, zeroY), 3.5, 3.5);
            var label = breakeven.ToString("0.##");
            var labelWidth = MeasureText(label, UiTokens.Fonts.Micro);
            var labelX = Math.Clamp(x - labelWidth / 2, left + 2, left + width - labelWidth - 2);
            if (breakevenLabels.Any(previousX => Math.Abs(previousX - labelX) < labelWidth + 6)) continue;
            breakevenLabels.Add(labelX);
            var labelY = zeroY - 17;
            if (labelY < top + 2) labelY = zeroY + 5;
            context.DrawRectangle(AppTheme.ChartBackground, null,
                new Rect(labelX - 2, labelY - 1, labelWidth + 4, 14));
            context.DrawText(
                new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface(AppTheme.UiFontFamily), 11, AppTheme.Accent),
                new Point(labelX, labelY));
        }

        // 十字线读数。
        if (_hover is { } hover && hover.X >= left && hover.X <= left + width
            && hover.Y >= top && hover.Y <= top + height)
        {
            var underlying = curve.Low + (hover.X - left) / width * (curve.High - curve.Low);
            var index = Math.Clamp(
                (int)Math.Round((underlying - curve.Low) / (curve.High - curve.Low) * (curve.Current.Length - 1)),
                0,
                curve.Current.Length - 1);
            var profit = curve.Current[index];
            var crossPen = new Pen(AppTheme.Text, 1, dashStyle: DashStyle.Dash);
            context.DrawLine(crossPen, new Point(hover.X, top), new Point(hover.X, top + height));
            context.DrawLine(crossPen, new Point(left, Y(profit)), new Point(left + width, Y(profit)));
            Text(context, $"{underlying:0.##}", Math.Min(hover.X + 3, left + width - 44), top + height - 13, AppTheme.Text, UiTokens.Fonts.Micro);
            Text(context, Compact(profit), Math.Min(hover.X + 3, left + width - 56), Y(profit) - 13, AppTheme.Text, UiTokens.Fonts.Micro);
        }
    }

    private void RebuildCurve()
    {
        if (_spot <= 0)
        {
            _curve = default;
            return;
        }
        var low = _spot * (1 - _rangePct / 100);
        var high = _spot * (1 + _rangePct / 100);
        if (high - low < 1e-9) high = low + 1;
        const int samples = 161;
        var underlying = new double[samples];
        var current = new double[samples];
        var expiry = new double[samples];
        var min = 0d;
        var max = 0d;
        var years = _days / 365.25;
        var vol = _ivPct / 100;
        for (var index = 0; index < samples; index++)
        {
            var value = low + (high - low) * index / (samples - 1);
            underlying[index] = value;
            var currentProfit = 0d;
            var expiryProfit = 0d;
            foreach (var leg in _legs)
            {
                var row = leg.Row;
                var premium = Premium(row);
                expiryProfit += ExpiryProfit(
                    leg.IsCall, leg.IsLong, row.Strike, premium, leg.Quantity, value);
                currentProfit += CurrentProfit(
                    leg.IsCall, leg.IsLong, row.Strike, premium, leg.Quantity, value, years, vol);
            }
            current[index] = currentProfit;
            expiry[index] = expiryProfit;
            min = Math.Min(min, Math.Min(currentProfit, expiryProfit));
            max = Math.Max(max, Math.Max(currentProfit, expiryProfit));
        }
        var padding = Math.Max(1, (max - min) * 0.12);
        _curve = (low, high, min - padding, max + padding, underlying, current, expiry);
    }

    private static StreamGeometry BuildGeometry(
        IReadOnlyList<double> xs,
        IReadOnlyList<double> ys,
        Func<double, double> x,
        Func<double, double> y)
    {
        var geometry = new StreamGeometry();
        using var path = geometry.Open();
        path.BeginFigure(new Point(x(xs[0]), y(ys[0])), isFilled: false);
        for (var index = 1; index < xs.Count; index++)
        {
            path.LineTo(new Point(x(xs[index]), y(ys[index])));
        }
        path.EndFigure(isClosed: false);
        return geometry;
    }

    private static double Premium(OptionRow row) =>
        double.TryParse(row.Last, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;

    /// <summary>单条腿的到期损益；卖出腿以权利金收入减去内在价值计算。</summary>
    internal static double ExpiryProfit(
        bool isCall,
        bool isLong,
        double strike,
        double premium,
        int quantity,
        double underlying,
        double multiplier = Multiplier)
    {
        var intrinsic = isCall
            ? Math.Max(underlying - strike, 0)
            : Math.Max(strike - underlying, 0);
        var direction = isLong ? 1 : -1;
        return (intrinsic - premium) * Math.Clamp(quantity, 1, 999) * multiplier * direction;
    }

    /// <summary>单条腿按 IV/剩余期限估值的浮动损益。</summary>
    internal static double CurrentProfit(
        bool isCall,
        bool isLong,
        double strike,
        double premium,
        int quantity,
        double underlying,
        double years,
        double vol,
        double multiplier = Multiplier)
    {
        var value = BlackScholes(isCall, underlying, strike, years, vol);
        var direction = isLong ? 1 : -1;
        return (value - premium) * Math.Clamp(quantity, 1, 999) * multiplier * direction;
    }

    private static double BlackScholes(bool isCall, double spot, double strike, double years, double vol)
    {
        if (!(spot > 0) || !(strike > 0)) return 0;
        var intrinsic = isCall ? Math.Max(spot - strike, 0) : Math.Max(strike - spot, 0);
        if (!(years > 1e-9) || !(vol > 0)) return intrinsic;
        var sqrt = Math.Sqrt(years);
        var d1 = (Math.Log(spot / strike) + (Rate + vol * vol / 2) * years) / (vol * sqrt);
        var d2 = d1 - vol * sqrt;
        var discounted = strike * Math.Exp(-Rate * years);
        var price = isCall
            ? spot * NormalCdf(d1) - discounted * NormalCdf(d2)
            : discounted * NormalCdf(-d2) - spot * NormalCdf(-d1);
        return Math.Max(price, intrinsic);
    }

    private static double NormalCdf(double value) =>
        0.5 * (1 + Erf(value / Math.Sqrt(2)));

    private static double Erf(double value)
    {
        var sign = value < 0 ? -1 : 1;
        var x = Math.Abs(value);
        var t = 1 / (1 + 0.3275911 * x);
        var y = 1 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t
                     - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return sign * y;
    }

    private static string Compact(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 100_000_000) return $"{value / 100_000_000:0.##}亿";
        if (abs >= 10_000) return $"{value / 10_000:0.#}万";
        return value.ToString("0.#");
    }

    private static void DrawCentered(
        DrawingContext context,
        string text,
        double centerX,
        double y,
        IBrush brush,
        double size,
        double minX,
        double maxX)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(AppTheme.UiFontFamily),
            size,
            brush);
        var x = Math.Clamp(centerX - formatted.Width / 2, minX, Math.Max(minX, maxX - formatted.Width));
        context.DrawText(formatted, new Point(x, y));
    }

    private static double MeasureText(string text, double size) =>
        new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(AppTheme.UiFontFamily),
            size,
            AppTheme.Muted).Width;

    private static void Text(
        DrawingContext context,
        string text,
        double x,
        double y,
        IBrush brush,
        double size)
    {
        context.DrawText(
            new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(AppTheme.UiFontFamily),
                size,
                brush),
            new Point(x, y));
    }
}
