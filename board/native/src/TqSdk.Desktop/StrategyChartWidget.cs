using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Chart.Core;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>策略页 K 线：显示所选策略首个合约的 bars、策略声明的指标线和影子成交买卖点。</summary>
internal sealed class StrategyChartWidget : UserControl
{
    private readonly StrategyWorkbenchState _state;
    private readonly WorkspaceChartWidget _chart = new();
    private readonly StackPanel _legend = new() { Spacing = 2 };

    public StrategyChartWidget(StrategyWorkbenchState state)
    {
        _state = state;
        var legendBorder = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4),
            Margin = new Thickness(8, 28, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = _legend,
        };
        var root = new Grid();
        root.Children.Add(_chart);
        root.Children.Add(legendBorder);
        Content = root;
        Loaded += (_, _) =>
        {
            _state.Changed += OnStateChanged;
            Refresh();
        };
        Unloaded += (_, _) => _state.Changed -= OnStateChanged;
    }

    private void OnStateChanged() => Refresh();

    public void ApplyTheme() => _chart.ApplyTheme();

    private void Refresh()
    {
        _legend.Children.Clear();
        var session = _state.SelectedSession;
        var symbol = session?.Symbols.FirstOrDefault()
                     ?? _state.SelectedDescriptor?.Symbols.FirstOrDefault();
        if (symbol is null || session is null)
        {
            _chart.SetScene(EmptyScene(symbol ?? "--"));
            return;
        }
        // 回测运行中只取最近窗口，避免每根 bar 刷新都复制完整历史；
        // 回测结束后取完整区间，否则长区间只能看到最后约 600 根（日线约 2 年）。
        var showFullHistory = session.IsBacktest && !session.IsRunning;
        var source = showFullHistory
            ? session.Bars(symbol)
            : session.BarsTail(symbol, StrategyChartWindow.RunningWindowBars);
        if (source.Count == 0)
        {
            _chart.SetScene(EmptyScene(symbol));
            return;
        }
        var bars = StrategyChartWindow.Select(source, showFullHistory).ToArray();
        AppLog.Debug(
            "Strategy",
            $"chart {symbol} source={source.Count} bars={bars.Length} " +
            $"backtest={session.IsBacktest} running={session.IsRunning}");
        var barsByTime = new Dictionary<long, int>(bars.Length);
        for (var index = 0; index < bars.Length; index++) barsByTime[bars[index].TimeMs] = index;
        var plots = session.Descriptor.Plots ?? [];
        var hasSubPane = plots.Any(plot => plot.Pane == StrategyPlotPane.Sub);
        var panes = new List<ChartPane>
        {
            new("main", "主图", ChartPaneKind.Main, 3),
            new("volume", "成交量", ChartPaneKind.Volume, 1),
        };
        if (hasSubPane)
        {
            panes.Add(new ChartPane("strategy-sub", "策略副图", ChartPaneKind.Sub, 1.5));
        }
        var series = new List<ChartSeries>();
        var plotIndex = 0;
        foreach (var plot in plots)
        {
            var points = session.PlotSeries(plot.Id);
            if (points.Count == 0) continue;
            var values = Enumerable.Repeat(double.NaN, bars.Length).ToArray();
            foreach (var point in points)
            {
                if (barsByTime.TryGetValue(point.TimeMs, out var index))
                {
                    values[index] = point.Value;
                }
            }
            var color = PlotColor(plot, plotIndex++);
            series.Add(new ChartSeries(
                plot.Id,
                plot.Pane == StrategyPlotPane.Sub ? "strategy-sub" : "main",
                plot.Title,
                ChartSeriesKind.Line,
                values,
                color,
                LineWidth: 1.4));
            AddLegend(plot.Title, color);
        }

        ChartMarker[] markers;
        if (session.Execution.Mode == StrategyExecutionMode.Shadow)
        {
            var fills = session.Account.Fills
                .Where(fill => string.Equals(fill.Symbol, symbol, StringComparison.Ordinal))
                .TakeLast(5_000)
                .ToArray();
            var showLabels = fills.Length <= 80;
            markers = fills
                .Select(fill => new ChartMarker(
                    StrategyChartWindow.NearestIndex(bars, fill.TimeMs),
                    fill.Price,
                    fill.IsBuy ? ChartMarkerKind.Buy : ChartMarkerKind.Sell,
                    showLabels ? $"{(fill.IsBuy ? "B" : "S")} {fill.Quantity:G}" : null))
                .Where(marker => marker.BarIndex >= 0)
                .ToArray();
        }
        else
        {
            var records = session.ExecutionRecords
                .Where(record => string.Equals(record.Symbol, symbol, StringComparison.Ordinal)
                                 && record.Status is "Submitted" or "Pending")
                .TakeLast(5_000)
                .ToArray();
            var showLabels = records.Length <= 80;
            markers = records
                .Select(record => new ChartMarker(
                    StrategyChartWindow.NearestIndex(bars, record.TimeMs),
                    record.LimitPrice,
                    record.IsBuy ? ChartMarkerKind.Buy : ChartMarkerKind.Sell,
                    showLabels
                        ? $"{(record.IsBuy ? "B" : "S")} {record.Offset} {record.Quantity}"
                        : null))
                .Where(marker => marker.BarIndex >= 0)
                .ToArray();
        }
        _chart.SetScene(new ChartScene
        {
            Symbol = symbol,
            PeriodLabel = PeriodLabel(_state.SelectedPeriodNs),
            PeriodNs = _state.SelectedPeriodNs,
            PriceDecimals = 2,
            Bars = bars.Select(bar => new Bar(
                bar.TimeMs, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume)).ToArray(),
            Panes = panes,
            Series = series,
            Markers = markers,
        });
    }

    private void AddLegend(string title, ChartColor color)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
        };
        row.Children.Add(new Border
        {
            Width = 12,
            Height = 3,
            Background = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _legend.Children.Add(row);
    }

    private static ChartColor PlotColor(StrategyPlotDescriptor plot, int index)
    {
        if (!string.IsNullOrWhiteSpace(plot.Color))
        {
            return ChartColor.FromHex(plot.Color);
        }
        return ChartColor.FromHex(
            AppTheme.StrategyPlotColors[index % AppTheme.StrategyPlotColors.Length]);
    }

    private static ChartScene EmptyScene(string symbol) => new()
    {
        Symbol = symbol,
        PeriodLabel = "策略",
        PriceDecimals = 2,
        Bars = [],
        Panes =
        [
            new ChartPane("main", "主图", ChartPaneKind.Main, 3),
            new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1),
        ],
    };

    private static string PeriodLabel(long durationNs) => durationNs switch
    {
        60_000_000_000 => "1m",
        180_000_000_000 => "3m",
        300_000_000_000 => "5m",
        900_000_000_000 => "15m",
        1_800_000_000_000 => "30m",
        3_600_000_000_000 => "1h",
        86_400_000_000_000 => "1d",
        _ => "策略",
    };
}
