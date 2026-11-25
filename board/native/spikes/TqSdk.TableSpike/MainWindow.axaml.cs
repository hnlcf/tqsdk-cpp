using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace TqSdk.TableSpike;

public partial class MainWindow : Window
{
    private readonly SpikeViewModel _viewModel;
    private readonly DispatcherTimer _updateTimer;
    private readonly DispatcherTimer? _autoCloseTimer;
    private readonly DispatcherTimer? _scrollTimer;
    private readonly bool _smoothScroll;
    private readonly int _scrollStep;
    private readonly bool _updatesEnabled;
    private int _scrollIndex;
    private int _scrollMode = -1;
    private double _scrollOffset;
    private IScrollable? _scrollable;
    private int _scrollTicks;
    private bool _metricsDumped;

    public MainWindow()
    {
        InitializeComponent();
        var rowCount = int.TryParse(Environment.GetEnvironmentVariable("TQSDK_SPIKE_ROWS"), out var parsedRows)
            ? Math.Max(1, parsedRows)
            : 10_000;
        _viewModel = new SpikeViewModel(rowCount);
        DataContext = _viewModel;

        var mode = Environment.GetEnvironmentVariable("TQSDK_SPIKE_MODE");
        Tabs.SelectedIndex = string.Equals(mode, "tableview", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        _updatesEnabled = Environment.GetEnvironmentVariable("TQSDK_SPIKE_UPDATES") != "0";
        _updateTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(250),
            DispatcherPriority.Background,
            (_, _) => _viewModel.Tick());
        _updateTimer.Stop();

        var autoCloseMs = int.TryParse(
            Environment.GetEnvironmentVariable("TQSDK_SPIKE_AUTO_CLOSE_MS"),
            out var parsedAutoClose)
            ? parsedAutoClose
            : 0;
        if (autoCloseMs > 0)
        {
            _autoCloseTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(autoCloseMs),
                DispatcherPriority.Background,
                (_, _) =>
                {
                    DumpMetrics();
                    Close();
                });
            _autoCloseTimer.Stop();
        }

        _smoothScroll = Environment.GetEnvironmentVariable("TQSDK_SPIKE_SMOOTH_SCROLL") == "1";
        _scrollStep = int.TryParse(
            Environment.GetEnvironmentVariable("TQSDK_SPIKE_SCROLL_STEP"),
            out var parsedScrollStep)
            ? Math.Max(1, parsedScrollStep)
            : 997;
        var scrollMs = int.TryParse(
            Environment.GetEnvironmentVariable("TQSDK_SPIKE_SCROLL_MS"),
            out var parsedScrollMs)
            ? parsedScrollMs
            : 0;
        if (scrollMs > 0)
        {
            _scrollTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(scrollMs),
                DispatcherPriority.Background,
                (_, _) => ScrollTick());
            _scrollTimer.Stop();
        }

        Opened += (_, _) =>
        {
            _viewModel.Start(this);
            if (Tabs.SelectedIndex == 0) Grid.SelectedIndex = 5;
            else TableView.SelectedIndex = 5;
            if (_updatesEnabled) _updateTimer.Start();
            _autoCloseTimer?.Start();
            _scrollTimer?.Start();
        };
        Closed += (_, _) =>
        {
            _updateTimer.Stop();
            _autoCloseTimer?.Stop();
            _scrollTimer?.Stop();
            _viewModel.Stop();
            DumpMetrics();
        };
    }

    private void OnSortSymbol(object? sender, RoutedEventArgs e)
    {
        _viewModel.SortBySymbol();
        Grid.SelectedItem = null;
    }

    private void OnSortProfit(object? sender, RoutedEventArgs e)
    {
        _viewModel.SortByProfit();
        Grid.SelectedItem = null;
    }

    private void OnToggleName(object? sender, RoutedEventArgs e)
    {
        var visible = !Grid.Columns[1].IsVisible;
        Grid.Columns[1].IsVisible = visible;
        TableView.Columns[1].IsVisible = visible;
    }

    private void OnDumpWidths(object? sender, RoutedEventArgs e)
    {
        var widths = CaptureWidths();
        var path = WriteWidths(widths);
        WidthText.Text = $"widths: {path}";
    }

    private void OnReverseClick(object? sender, RoutedEventArgs e) => _viewModel.CountAction();

    private void ScrollTick()
    {
        if (_viewModel.Rows.Count == 0) return;
        if (_smoothScroll && Tabs.SelectedIndex == 1)
        {
            if (_scrollMode != Tabs.SelectedIndex || _scrollable is null)
            {
                _scrollMode = Tabs.SelectedIndex;
                _scrollable = TableView.Scroll;
                _scrollOffset = 0;
                if (_scrollable is null)
                {
                    Console.WriteLine("SCROLL_VIEWER null");
                    return;
                }
                Console.WriteLine(
                    $"SCROLL_VIEWER extent={_scrollable.Extent.Height:F0} "
                    + $"viewport={_scrollable.Viewport.Height:F0}");
            }
            var scrollable = _scrollable;
            if (scrollable is null) return;
            var max = Math.Max(0, scrollable.Extent.Height - scrollable.Viewport.Height);
            _scrollOffset += 30;
            if (_scrollOffset > max) _scrollOffset = 0;
            scrollable.Offset = new Vector(0, _scrollOffset);
            if (++_scrollTicks % 60 == 0)
            {
                Console.WriteLine(
                    $"SCROLL offset={_scrollOffset:F0} actual={scrollable.Offset.Y:F0} max={max:F0}");
            }
            return;
        }

        _scrollIndex = (_scrollIndex + _scrollStep) % _viewModel.Rows.Count;
        var item = _viewModel.Rows[_scrollIndex];
        if (Tabs.SelectedIndex == 0)
        {
            Grid.ScrollIntoView(item, Grid.Columns[0]);
        }
        else
        {
            TableView.ScrollIntoView(item);
        }
    }

    private List<ColumnWidth> CaptureWidths()
    {
        if (Tabs.SelectedIndex == 0)
        {
            return Grid.Columns
                .Select(column => new ColumnWidth(
                    column.Header?.ToString() ?? "",
                    column.ActualWidth,
                    column.IsVisible))
                .ToList();
        }
        return TableView.Columns
            .Select(column => new ColumnWidth(
                column.Header?.ToString() ?? "",
                column.ActualWidth,
                column.IsVisible))
            .ToList();
    }

    private static string WriteWidths(IReadOnlyList<ColumnWidth> widths)
    {
        var path = Path.Combine(Path.GetTempPath(), "tqsdk_table_spike_widths.json");
        File.WriteAllText(path, JsonSerializer.Serialize(widths, JsonOptions));
        return path;
    }

    private void DumpMetrics()
    {
        if (_metricsDumped) return;
        _metricsDumped = true;
        var mode = Tabs.SelectedIndex == 0 ? "DataGrid" : "TableView";
        var snapshot = _viewModel.SnapshotMetrics();
        var payload = new
        {
            mode,
            rows = snapshot.Rows,
            updates = snapshot.Updates,
            lastBatchMs = snapshot.LastBatchMs,
            frameP50Ms = snapshot.Frames.P50,
            frameP95Ms = snapshot.Frames.P95,
            frameP99Ms = snapshot.Frames.P99,
            frameSamples = snapshot.Frames.Samples,
            actionClicks = snapshot.ActionClicks,
            selected = Tabs.SelectedIndex == 0
                ? (Grid.SelectedItem as PositionRow)?.Symbol
                : (TableView.SelectedItem as PositionRow)?.Symbol,
            scrollMs = Environment.GetEnvironmentVariable("TQSDK_SPIKE_SCROLL_MS"),
            smoothScroll = _smoothScroll,
            scrollStep = _scrollStep,
            updatesEnabled = _updatesEnabled,
            widths = CaptureWidths(),
            at = DateTimeOffset.Now,
        };
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var path = Path.Combine(Path.GetTempPath(), "tqsdk_table_spike_metrics.json");
        File.WriteAllText(path, json);
        Console.WriteLine("TABLE_SPIKE_METRICS " + json.Replace('\n', ' '));
        WidthText.Text = $"metrics: {path}";
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed record ColumnWidth(string Header, double Width, bool Visible);
}
