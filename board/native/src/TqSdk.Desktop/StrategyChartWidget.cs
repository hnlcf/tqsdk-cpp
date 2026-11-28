using Avalonia.Controls;
using TqSdk.Chart.Core;
using TqSdk.Strategy.Trading;

namespace TqSdk.Desktop;

/// <summary>策略页 K 线：显示所选策略首个合约的 bars + 影子成交买卖点。</summary>
internal sealed class StrategyChartWidget : UserControl
{
    private readonly StrategyWorkbenchState _state;
    private readonly WorkspaceChartWidget _chart = new();

    public StrategyChartWidget(StrategyWorkbenchState state)
    {
        _state = state;
        Content = _chart;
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
        var session = _state.SelectedSession;
        var symbol = session?.Descriptor.Symbols.FirstOrDefault()
                     ?? _state.SelectedDescriptor?.Symbols.FirstOrDefault();
        if (symbol is null || session is null)
        {
            _chart.SetScene(EmptyScene(symbol ?? "--"));
            return;
        }
        var source = session.Bars(symbol);
        if (source.Count == 0)
        {
            _chart.SetScene(EmptyScene(symbol));
            return;
        }
        var bars = source.TakeLast(600).ToArray();
        var fillBars = bars.Select(bar => bar.TimeMs).ToArray();
        var markers = session.Account.Fills
            .Where(fill => string.Equals(fill.Symbol, symbol, StringComparison.Ordinal))
            .Select(fill => new ChartMarker(
                NearestIndex(fillBars, fill.TimeMs),
                fill.Price,
                fill.IsBuy ? ChartMarkerKind.Buy : ChartMarkerKind.Sell,
                $"{(fill.IsBuy ? "B" : "S")} {fill.Quantity:G}"))
            .Where(marker => marker.BarIndex >= 0)
            .TakeLast(300)
            .ToArray();
        _chart.SetScene(new ChartScene
        {
            Symbol = symbol,
            PeriodLabel = PeriodLabel(_state.SelectedPeriodNs),
            PriceDecimals = 2,
            Bars = bars.Select(bar => new Bar(
                bar.TimeMs, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume)).ToArray(),
            Panes =
            [
                new ChartPane("main", "主图", ChartPaneKind.Main, 3),
                new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1),
            ],
            Markers = markers,
        });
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

    private static int NearestIndex(IReadOnlyList<long> times, long timeMs)
    {
        for (var index = 0; index < times.Count; index++)
        {
            if (times[index] >= timeMs) return index;
        }
        return times.Count - 1;
    }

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
