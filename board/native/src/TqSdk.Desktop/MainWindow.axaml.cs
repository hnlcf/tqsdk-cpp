using Avalonia.Controls;
using Avalonia.Threading;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _metricsTimer;
    private string _source = "initializing";
    private string _symbol = "";
    private string _period = "";
    private int _barCount;
    private Bar[]? _bars;
    private MarketStreamClient? _stream;
    private int _streamStatusCode = (int)MarketStreamStatus.Offline;
    private double? _lastAppliedPrice;

    public MainWindow()
    {
        InitializeComponent();
        _metricsTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(250),
            DispatcherPriority.Background,
            (_, _) => UpdateStatus());
        _metricsTimer.Start();
        Opened += async (_, _) => await LoadAsync();
        Closed += async (_, _) =>
        {
            _metricsTimer.Stop();
            if (_stream is not null) await _stream.DisposeAsync();
        };
    }

    private async Task LoadAsync()
    {
        var baseUrl = Environment.GetEnvironmentVariable("TQSDK_NODE_URL")
            ?? "http://127.0.0.1:18081";
        var token = Environment.GetEnvironmentVariable("TQSDK_NODE_TOKEN");
        try
        {
            var options = new TqSdkConnectionOptions
            {
                BaseUri = new Uri(baseUrl, UriKind.Absolute),
                Token = token,
            };
            using var client = new TqSdkRestClient(options);
            var response = await client.GetKlineAsync(
                "SHFE.rb2701",
                60_000_000_000,
                limit: 5_000,
                width: 600);
            if (response.Bars.Count == 0)
            {
                throw new InvalidOperationException("node returned zero bars");
            }

            var bars = response.Bars.Select(ToBar).ToArray();
            ShowScene("SHFE.rb2701", "1m", bars, $"node {baseUrl} · {response.Source ?? "unknown"}");
            StartStream(options, "SHFE.rb2701");
        }
        catch (Exception exception)
        {
            var bars = GenerateBars(20_000);
            ShowScene("SYNTH.rb", "1m", bars, $"synthetic fallback · {exception.Message}");
        }
    }

    private void StartStream(TqSdkConnectionOptions options, string symbol)
    {
        _stream = new MarketStreamClient(options);
        _stream.StatusChanged += status => Volatile.Write(ref _streamStatusCode, (int)status);
        _stream.SetSubscription([symbol]);
        _stream.Start();
    }

    private void ShowScene(string symbol, string period, IReadOnlyList<Bar> bars, string source)
    {
        _source = source;
        _symbol = symbol;
        _period = period;
        _barCount = bars.Count;
        _bars = bars.ToArray();
        _lastAppliedPrice = null;
        SymbolText.Text = symbol;
        PeriodText.Text = period;
        QuoteText.Text = "";
        var scene = BuildScene(symbol, period, _bars);
        Chart.SetScene(scene);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        ApplyLiveQuote();
        var metrics = Chart.LastMetrics;
        var streamStatus = (MarketStreamStatus)Volatile.Read(ref _streamStatusCode);
        var stream = _stream is null ? "" : $" · ws {streamStatus.ToString().ToLowerInvariant()}";
        StatusText.Text =
            $"{_source}{stream} · bars {_barCount:N0} · visible {metrics.VisibleBars:N0} · "
            + $"panes {metrics.PaneCount} · render {metrics.FrameMilliseconds:F2} ms";
    }

    private void ApplyLiveQuote()
    {
        if (_stream is null || _bars is null || _bars.Length == 0) return;
        if (!_stream.Quotes.TryGet(_symbol, out var quote) || quote?.LastPrice is not double last || last <= 0)
        {
            return;
        }
        if (_lastAppliedPrice is double previous && Math.Abs(previous - last) < 1e-9) return;

        _lastAppliedPrice = last;
        var change = quote.PreSettlement is > 0
            ? (last - quote.PreSettlement.Value) / quote.PreSettlement.Value * 100
            : (double?)null;
        QuoteText.Text = change is null
            ? last.ToString("F1")
            : $"{last:F1}  {change:+0.00;-0.00;0.00}%";

        var bars = (Bar[])_bars.Clone();
        var lastBar = bars[^1];
        bars[^1] = lastBar with
        {
            Close = last,
            High = Math.Max(lastBar.High, last),
            Low = Math.Min(lastBar.Low, last),
        };
        _bars = bars;
        Chart.SetScene(BuildScene(_symbol, _period, bars), fit: false);
    }

    private static ChartScene BuildScene(
        string symbol,
        string period,
        IReadOnlyList<Bar> bars)
    {
        var ema20 = Ema(bars, 20);
        var ema60 = Ema(bars, 60);
        var rsi14 = Rsi(bars, 14);
        return new ChartScene
        {
            Symbol = symbol,
            PeriodLabel = period,
            PriceDecimals = 1,
            Bars = bars,
            Panes =
            [
                new ChartPane("main", "主图", ChartPaneKind.Main, 4.2),
                new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1.1),
                new ChartPane("trend", "EMA 20 / 60", ChartPaneKind.Sub, 1.25),
                new ChartPane("rsi", "RSI 14", ChartPaneKind.Sub, 1.25),
            ],
            Series =
            [
                new ChartSeries(
                    "ema20",
                    "trend",
                    "EMA20",
                    ChartSeriesKind.Line,
                    ema20,
                    ChartColor.FromHex("#f0b90b"),
                    1.2),
                new ChartSeries(
                    "ema60",
                    "trend",
                    "EMA60",
                    ChartSeriesKind.Line,
                    ema60,
                    ChartColor.FromHex("#53b7ff"),
                    1.2),
                new ChartSeries(
                    "rsi14",
                    "rsi",
                    "RSI14",
                    ChartSeriesKind.Line,
                    rsi14,
                    ChartColor.FromHex("#a78bfa"),
                    1.2),
            ],
        };
    }

    private static Bar ToBar(KlineBarDto bar) =>
        new(
            TimestampToMilliseconds(bar.DateTime),
            bar.Open,
            bar.High,
            bar.Low,
            bar.Close,
            bar.Volume);

    private static long TimestampToMilliseconds(long value)
    {
        if (value >= 100_000_000_000_000_000) return value / 1_000_000;
        if (value >= 100_000_000_000_000) return value / 1_000;
        if (value >= 100_000_000_000) return value;
        return value * 1_000;
    }

    private static Bar[] GenerateBars(int count)
    {
        var bars = new Bar[count];
        var random = new Random(7);
        var started = DateTimeOffset.UtcNow.AddMinutes(-count).ToUnixTimeMilliseconds();
        var previous = 3_800d;
        for (var index = 0; index < count; index++)
        {
            var drift = Math.Sin(index / 900d) * 0.35 + (random.NextDouble() - 0.5) * 2.2;
            var open = previous;
            var close = Math.Max(10, open + drift);
            var high = Math.Max(open, close) + random.NextDouble() * 1.4;
            var low = Math.Min(open, close) - random.NextDouble() * 1.4;
            bars[index] = new Bar(
                started + index * 60_000L,
                open,
                high,
                low,
                close,
                120 + random.NextInt64(0, 7_500));
            previous = close;
        }
        return bars;
    }

    private static double[] Ema(IReadOnlyList<Bar> bars, int period)
    {
        var output = new double[bars.Count];
        for (var index = 0; index < output.Length; index++) output[index] = double.NaN;
        if (period <= 0 || bars.Count < period) return output;
        var smoothing = 2d / (period + 1);
        var seed = 0d;
        for (var index = 0; index < period; index++) seed += bars[index].Close;
        var ema = seed / period;
        output[period - 1] = ema;
        for (var index = period; index < bars.Count; index++)
        {
            ema = bars[index].Close * smoothing + ema * (1 - smoothing);
            output[index] = ema;
        }
        return output;
    }

    private static double[] Rsi(IReadOnlyList<Bar> bars, int period)
    {
        var output = new double[bars.Count];
        for (var index = 0; index < output.Length; index++) output[index] = double.NaN;
        if (period <= 0 || bars.Count <= period) return output;

        var gain = 0d;
        var loss = 0d;
        for (var index = 1; index <= period; index++)
        {
            var change = bars[index].Close - bars[index - 1].Close;
            if (change >= 0) gain += change;
            else loss -= change;
        }
        var averageGain = gain / period;
        var averageLoss = loss / period;
        output[period] = RsiValue(averageGain, averageLoss);

        for (var index = period + 1; index < bars.Count; index++)
        {
            var change = bars[index].Close - bars[index - 1].Close;
            var currentGain = change > 0 ? change : 0;
            var currentLoss = change < 0 ? -change : 0;
            averageGain = (averageGain * (period - 1) + currentGain) / period;
            averageLoss = (averageLoss * (period - 1) + currentLoss) / period;
            output[index] = RsiValue(averageGain, averageLoss);
        }
        return output;
    }

    private static double RsiValue(double averageGain, double averageLoss)
    {
        if (averageLoss <= 1e-12) return 100;
        var relativeStrength = averageGain / averageLoss;
        return 100 - 100 / (1 + relativeStrength);
    }
}
