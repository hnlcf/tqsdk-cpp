using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>
/// ATM 隐含波动率期限结构。数据来自 node 的 /option/surface：每个到期日
/// 取离 ATM 行权价最近的 CALL/PUT 平均 IV，仅用于观察，不参与定价或下单。
/// </summary>
internal sealed class OptionTermStructureWindow : Window
{
    private readonly TqSdkRestClient _client;
    private readonly string _underlying;
    private readonly double _spot;
    private readonly OptionTermStructurePlot _plot = new();
    private readonly TextBlock _status;

    private OptionTermStructureWindow(
        TqSdkRestClient client,
        string underlying,
        double spot)
    {
        _client = client;
        _underlying = underlying;
        _spot = spot;
        Title = $"期限结构 · {underlying}";
        Width = 820;
        Height = 500;
        MinWidth = 520;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Background;
        Foreground = AppTheme.Text;
        _status = new TextBlock
        {
            Text = "正在计算 ATM 隐含波动率...",
            FontSize = UiTokens.Fonts.Label,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Height = 34,
            Margin = new Thickness(10, 0),
        };
        header.Children.Add(new TextBlock
        {
            Text = $"{underlying}  ·  ATM IV 期限结构",
            FontSize = UiTokens.Fonts.Subtitle,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Accent,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(_status, 1);
        header.Children.Add(_status);
        var body = new Grid
        {
            RowDefinitions = new RowDefinitions("34,*"),
            Children = { header, _plot },
        };
        Grid.SetRow(_plot, 1);
        Content = body;
        Opened += async (_, _) => await LoadAsync();
    }

    public static async Task ShowAsync(
        Window owner,
        TqSdkRestClient client,
        string underlying,
        double spot)
    {
        if (string.IsNullOrWhiteSpace(underlying)) return;
        var window = new OptionTermStructureWindow(client, underlying, spot);
        await window.ShowDialog(owner);
    }

    private async Task LoadAsync()
    {
        try
        {
            var surface = await _client.GetOptionSurfaceAsync(
                _underlying,
                spot: _spot > 0 ? _spot : null,
                model: "american",
                steps: 120);
            var points = BuildPoints(surface);
            _plot.SetPoints(points);
            _status.Text = points.Count == 0
                ? "没有可用的隐含波动率"
                : $"{points.Count} 个到期日 · {surface.Model} · {surface.Steps} steps";
        }
        catch (Exception exception)
        {
            _status.Text = "期限结构加载失败";
            _plot.SetError(exception.Message);
            AppLog.Warn("Options", "term structure unavailable", exception);
        }
    }

    internal static IReadOnlyList<OptionTermStructurePoint> BuildPoints(
        OptionSurfaceResponseDto surface)
    {
        var points = new List<OptionTermStructurePoint>();
        foreach (var expiry in surface.Expiries)
        {
            var rows = expiry.Rows
                .Where(row => row.ImpliedVolatility is > 0 && row.Strike is > 0)
                .ToArray();
            if (rows.Length == 0) continue;
            var atm = expiry.AtmStrike is > 0
                ? expiry.AtmStrike.Value
                : rows.Average(row => row.Strike!.Value);
            var nearestStrike = rows
                .Select(row => row.Strike!.Value)
                .OrderBy(strike => Math.Abs(strike - atm))
                .First();
            var ivs = rows
                .Where(row => Math.Abs(row.Strike!.Value - nearestStrike) < 1e-9)
                .Select(row => row.ImpliedVolatility!.Value)
                .ToArray();
            if (ivs.Length == 0) continue;
            var days = expiry.TimeToExpiry is > 0
                ? expiry.TimeToExpiry.Value * 365.25
                : 0;
            points.Add(new OptionTermStructurePoint(
                expiry.ExpireDatetime ?? 0,
                days,
                nearestStrike,
                ivs.Average()));
        }
        return points.OrderBy(point => point.ExpireDatetime).ToArray();
    }
}

internal readonly record struct OptionTermStructurePoint(
    double ExpireDatetime,
    double Days,
    double AtmStrike,
    double ImpliedVolatility);

/// <summary>简单的自绘期限结构曲线，不依赖 K 线渲染器或第三方图表控件。</summary>
internal sealed class OptionTermStructurePlot : Control
{
    private IReadOnlyList<OptionTermStructurePoint> _points = [];
    private string? _error;

    public void SetPoints(IReadOnlyList<OptionTermStructurePoint> points)
    {
        _points = points;
        _error = null;
        InvalidateVisual();
    }

    public void SetError(string message)
    {
        _points = [];
        _error = message;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(AppTheme.ChartBackground, Bounds);
        if (Bounds.Width < 160 || Bounds.Height < 100) return;
        if (_points.Count == 0)
        {
            Text(
                context,
                _error is null ? "暂无有效隐含波动率" : $"加载失败：{_error}",
                16,
                Bounds.Height / 2 - 8,
                AppTheme.Muted,
                UiTokens.Fonts.Label);
            return;
        }

        const double left = 58;
        const double right = 34;
        const double top = 24;
        const double bottom = 38;
        var width = Math.Max(1, Bounds.Width - left - right);
        var height = Math.Max(1, Bounds.Height - top - bottom);
        var minIv = _points.Min(point => point.ImpliedVolatility);
        var maxIv = _points.Max(point => point.ImpliedVolatility);
        if (Math.Abs(maxIv - minIv) < 1e-9)
        {
            minIv -= 0.01;
            maxIv += 0.01;
        }
        var padding = (maxIv - minIv) * 0.12;
        minIv = Math.Max(0, minIv - padding);
        maxIv += padding;
        double X(int index) => _points.Count == 1
            ? left + width / 2
            : left + index / (double)(_points.Count - 1) * width;
        double Y(double iv) => top + (maxIv - iv) / (maxIv - minIv) * height;

        var gridPen = new Pen(AppTheme.Border, 1);
        var axisPen = new Pen(AppTheme.Muted, 1);
        for (var step = 0; step <= 4; step++)
        {
            var iv = minIv + (maxIv - minIv) * step / 4;
            var y = Y(iv);
            context.DrawLine(gridPen, new Point(left, y), new Point(left + width, y));
            Text(context, $"{iv * 100:0.0}%", 4, y - 7, AppTheme.Muted, UiTokens.Fonts.Caption);
        }
        context.DrawLine(axisPen, new Point(left, top), new Point(left, top + height));
        context.DrawLine(axisPen, new Point(left, top + height), new Point(left + width, top + height));

        var linePen = new Pen(AppTheme.Accent, 1.8);
        for (var index = 1; index < _points.Count; index++)
        {
            context.DrawLine(
                linePen,
                new Point(X(index - 1), Y(_points[index - 1].ImpliedVolatility)),
                new Point(X(index), Y(_points[index].ImpliedVolatility)));
        }
        for (var index = 0; index < _points.Count; index++)
        {
            var point = _points[index];
            var x = X(index);
            var y = Y(point.ImpliedVolatility);
            context.DrawEllipse(AppTheme.Gold, null, new Point(x, y), 3.5, 3.5);
            var label = $"{point.ImpliedVolatility * 100:0.0}%";
            var labelWidth = MeasureText(label, UiTokens.Fonts.Caption);
            Text(
                context,
                label,
                Math.Clamp(x - labelWidth / 2, left + 2, left + width - labelWidth - 2),
                y - 16,
                AppTheme.Text,
                UiTokens.Fonts.Caption);
            var date = point.ExpireDatetime > 0
                ? ChartTimeText.ToChinaTime((long)(point.ExpireDatetime * 1000))
                    .ToString("MM-dd", CultureInfo.InvariantCulture)
                : $"{point.Days:0}d";
            var dateWidth = MeasureText(date, UiTokens.Fonts.Caption);
            Text(
                context,
                date,
                Math.Clamp(x - dateWidth / 2, left, left + width - dateWidth),
                top + height + 12,
                AppTheme.Muted,
                UiTokens.Fonts.Caption);
        }
        Text(
            context,
            "隐含波动率",
            6,
            4,
            AppTheme.Muted,
            UiTokens.Fonts.Caption);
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
        double size) =>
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
