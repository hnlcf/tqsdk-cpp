using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media;

namespace TqSdk.TableSpike;

public sealed class PositionRow : INotifyPropertyChanged
{
    private static readonly IBrush PositiveBrush = new SolidColorBrush(Color.Parse("#16c784"));
    private static readonly IBrush NegativeBrush = new SolidColorBrush(Color.Parse("#ea3943"));

    public required string Symbol { get; init; }
    public required string Name { get; init; }
    public required string Direction { get; init; }
    public required int Total { get; init; }
    public required double OpenAverage { get; init; }
    public double LastPrice { get; private set; }
    public required double Margin { get; init; }
    public double Profit { get; private set; }
    public double ProfitRatio { get; private set; }
    public bool IsLong { get; init; }

    public IBrush ProfitBrush => Profit >= 0 ? PositiveBrush : NegativeBrush;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(double lastPrice)
    {
        LastPrice = lastPrice;
        var delta = IsLong ? lastPrice - OpenAverage : OpenAverage - lastPrice;
        Profit = delta * Total * 10;
        ProfitRatio = OpenAverage <= 0 ? 0 : delta / OpenAverage;
        OnPropertyChanged(nameof(LastPrice));
        OnPropertyChanged(nameof(Profit));
        OnPropertyChanged(nameof(ProfitRatio));
        OnPropertyChanged(nameof(ProfitBrush));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class SpikeViewModel : INotifyPropertyChanged
{
    private readonly Random _random = new(7);
    private readonly List<PositionRow> _rows;
    private int _cursor;
    private double _lastBatchMs;
    private long _updates;

    public SpikeViewModel(int rowCount)
    {
        _rows = CreateRows(rowCount);
        Rows = _rows;
        FrameProbe = new FrameProbe();
    }

    public IReadOnlyList<PositionRow> Rows { get; private set; }
    public FrameProbe FrameProbe { get; }
    public int ActionClicks { get; private set; }
    public string StatusText { get; private set; } = "";
    public string MetricsText { get; private set; } = "";
    public string WidthText { get; private set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Start(TopLevel topLevel)
    {
        FrameProbe.Start(topLevel);
        Tick();
    }

    public void Stop() => FrameProbe.Stop();

    public void Tick()
    {
        var stopwatch = Stopwatch.StartNew();
        var updateCount = Math.Min(250, _rows.Count);
        for (var i = 0; i < updateCount; i++)
        {
            var row = _rows[_cursor++ % _rows.Count];
            var next = Math.Round(row.LastPrice + (_random.NextDouble() - 0.5) * 2, 1);
            row.Update(next);
        }
        stopwatch.Stop();
        _updates += updateCount;
        _lastBatchMs = stopwatch.Elapsed.TotalMilliseconds;

        var (p50, p95, p99, samples) = FrameProbe.Snapshot();
        StatusText =
            $"rows {_rows.Count:N0} · updates {_updates:N0} ({updateCount * 4:N0}/s) · "
            + $"batch {_lastBatchMs:F2} ms · clicks {ActionClicks}";
        MetricsText =
            $"frame p50 {p50:F1} / p95 {p95:F1} / p99 {p99:F1} ms · samples {samples}";
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(MetricsText));
    }

    public void SortBySymbol()
    {
        Rows = _rows.OrderBy(row => row.Symbol, StringComparer.Ordinal).ToList();
        _cursor = 0;
        OnPropertyChanged(nameof(Rows));
    }

    public void SortByProfit()
    {
        Rows = _rows.OrderByDescending(row => row.Profit).ToList();
        _cursor = 0;
        OnPropertyChanged(nameof(Rows));
    }

    public void CountAction()
    {
        ActionClicks++;
        OnPropertyChanged(nameof(StatusText));
    }

    public void SetWidthText(string text)
    {
        WidthText = text;
        OnPropertyChanged(nameof(WidthText));
    }

    public SpikeMetrics SnapshotMetrics() => new(
        Rows.Count,
        _updates,
        _lastBatchMs,
        FrameProbe.Snapshot(),
        ActionClicks);

    private static List<PositionRow> CreateRows(int count)
    {
        var random = new Random(42);
        var rows = new List<PositionRow>(count);
        for (var index = 0; index < count; index++)
        {
            var isLong = index % 2 == 0;
            var open = Math.Round(2_800 + random.NextDouble() * 1_200, 1);
            var last = Math.Round(open + (random.NextDouble() - 0.5) * 40, 1);
            var total = 1 + random.Next(50);
            var row = new PositionRow
            {
                Symbol = $"SHFE.rb{2_600 + index:D4}",
                Name = $"螺纹钢{index % 100:D2}",
                Direction = isLong ? "多" : "空",
                Total = total,
                OpenAverage = open,
                Margin = Math.Round(open * total * 10 * 0.12, 0),
                IsLong = isLong,
            };
            row.Update(last);
            rows.Add(row);
        }
        return rows;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public readonly record struct SpikeMetrics(
    int Rows,
    long Updates,
    double LastBatchMs,
    (double P50, double P95, double P99, int Samples) Frames,
    int ActionClicks);

public sealed class FrameProbe
{
    private readonly Queue<double> _samples = new();
    private TopLevel? _topLevel;
    private TimeSpan? _lastTimestamp;
    private bool _running;

    public void Start(TopLevel topLevel)
    {
        _topLevel = topLevel;
        _running = true;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    public void Stop() => _running = false;

    public (double P50, double P95, double P99, int Samples) Snapshot()
    {
        if (_samples.Count == 0) return (0, 0, 0, 0);
        var values = _samples.OrderBy(value => value).ToArray();
        return (
            Percentile(values, 0.50),
            Percentile(values, 0.95),
            Percentile(values, 0.99),
            values.Length);
    }

    private void OnFrame(TimeSpan timestamp)
    {
        if (!_running) return;
        if (_lastTimestamp is { } previous)
        {
            var milliseconds = (timestamp - previous).TotalMilliseconds;
            if (milliseconds is > 0 and < 1_000)
            {
                _samples.Enqueue(milliseconds);
                while (_samples.Count > 240) _samples.Dequeue();
            }
        }
        _lastTimestamp = timestamp;
        _topLevel?.RequestAnimationFrame(OnFrame);
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 1) return sorted[0];
        var position = (sorted.Length - 1) * percentile;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper) return sorted[lower];
        var weight = position - lower;
        return sorted[lower] * (1 - weight) + sorted[upper] * weight;
    }
}
