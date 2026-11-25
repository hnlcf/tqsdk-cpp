using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TqSdk.Cache;
using TqSdk.Catalog;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.Indicators;
using TqSdk.MarketData;
using TqSdk.MarketData.Client;
using TqSdk.Trading.Client;

namespace TqSdk.Desktop;

public partial class MainWindow : Window
{
    private readonly TerminalViewModel _viewModel = new();
    private readonly TradingBook _tradingBook = new();
    private readonly ObservableCollection<WatchItem> _watchlist = [];
    private readonly ObservableCollection<InstrumentSearchResult> _searchResults = [];
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _searchTimer;
    private readonly string[] _periodLabels = ["1m", "5m", "15m", "1h", "1d"];
    private readonly long[] _periodDurations =
    [
        60_000_000_000,
        300_000_000_000,
        900_000_000_000,
        3_600_000_000_000,
        86_400_000_000_000,
    ];

    private TqSdkConnectionOptions? _options;
    private TqSdkRestClient? _rest;
    private TqSdkTradingClient? _trading;
    private MarketStreamClient? _stream;
    private LocalMarketCache? _cache;
    private CatalogRepository? _catalog;
    private MarketDataRepository? _marketData;
    private Bar[]? _bars;
    private string _symbol = "SHFE.rb2701";
    private string _symbolName = "螺纹钢";
    private string _periodLabel = "1m";
    private long _durationNs = 60_000_000_000;
    private string? _account;
    private string _source = "initializing";
    private double? _lastAppliedPrice;
    private int _streamStatusCode = (int)MarketStreamStatus.Offline;
    private readonly bool _frameLogEnabled;
    private readonly Queue<double> _frameSamples = new();
    private readonly System.Diagnostics.Stopwatch _frameClock = new();
    private TimeSpan? _lastFrameTimestamp;
    private bool _updatingSearch;
    private bool _suppressWatchSelection;
    private bool _loaded;
    private WorkspaceWindow? _workspaceWindow;
    private bool _resizeSuspended;
    private string _pendingSearchText = "";
    private int _searchGeneration;
    private int _loadGeneration;

    public MainWindow()
    {
        InitializeComponent();
        ThemeButton.Content = AppTheme.IsLight ? "深色" : "浅色";
        Chart.Palette = AppTheme.Chart;
        AppTheme.ThemeChanged += OnThemeChanged;
        DataContext = _viewModel;
        SearchBox.ItemsSource = _searchResults;
        Watchlist.ItemsSource = _watchlist;
        foreach (var item in new[]
                 {
                     new WatchItem("SHFE.rb2701", "螺纹"),
                     new WatchItem("DCE.m2701", "豆粕"),
                     new WatchItem("CZCE.SA701", "纯碱"),
                     new WatchItem("CFFEX.IC2612", "中证"),
                 })
        {
            _watchlist.Add(item);
        }
        WatchlistCountText.Text = _watchlist.Count.ToString();
        _watchlist.CollectionChanged += (_, _) => UpdateStreamSubscription();
        PeriodBox.SelectedIndex = 0;

        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(250),
            DispatcherPriority.Background,
            (_, _) => OnTick());
        _timer.Stop();
        _resizeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            _resizeSuspended = false;
            OnTick();
        };
        _resizeTimer.Stop();
        _searchTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90),
        };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = RunSearchAsync(_pendingSearchText);
        };
        _searchTimer.Stop();
        PeriodBox.SelectionChanged += OnPeriodChanged;
        SizeChanged += (_, _) =>
        {
            _resizeSuspended = true;
            _resizeTimer.Stop();
            _resizeTimer.Start();
        };
        KeyDown += OnWindowKeyDown;
        _frameLogEnabled = Environment.GetEnvironmentVariable("TQSDK_FRAME_LOG") == "1";
        Opened += async (_, _) =>
        {
            if (_frameLogEnabled)
            {
                _frameClock.Start();
                RequestAnimationFrame(OnAnimationFrame);
            }
            await LoadAsync();
        };
        Closed += async (_, _) =>
        {
            AppTheme.ThemeChanged -= OnThemeChanged;
            _timer.Stop();
            _resizeTimer.Stop();
            _searchTimer.Stop();
            _workspaceWindow?.Close();
            if (_stream is not null) await _stream.DisposeAsync();
            _trading?.Dispose();
            _rest?.Dispose();
            _cache?.Dispose();
        };
    }

    private async Task LoadAsync()
    {
        var baseUrl = Environment.GetEnvironmentVariable("TQSDK_NODE_URL")
            ?? "http://127.0.0.1:18081";
        var token = Environment.GetEnvironmentVariable("TQSDK_NODE_TOKEN");
        try
        {
            _options = new TqSdkConnectionOptions
            {
                BaseUri = new Uri(baseUrl, UriKind.Absolute),
                Token = token,
            };
            _cache = new LocalMarketCache(
                Environment.GetEnvironmentVariable("TQSDK_CACHE_PATH")
                ?? LocalMarketCache.DefaultDatabasePath);
            _rest = new TqSdkRestClient(_options);
            _trading = new TqSdkTradingClient(_options);
            _catalog = new CatalogRepository(_rest, _cache);
            _marketData = new MarketDataRepository(_rest, _cache);
            _source = $"node {baseUrl}";
            _loaded = true;
            _timer.Start();

            var catalogTask = Task.Run(() => _catalog.InitializeAsync());
            await LoadTradingAsync();
            await LoadChartAsync(_symbol, _symbolName, fit: true);
            SelectWatchlist(_symbol);
            StartStream();
            if (Environment.GetEnvironmentVariable("TQSDK_OPEN_WORKSPACE") == "1")
            {
                OpenWorkspace();
            }
            try
            {
                var catalog = await catalogTask;
                StatusText.Text =
                    $"catalog {catalog.InstrumentCount:N0} · {catalog.UpdatedAt:HH:mm:ss} · {_source}";
            }
            catch (Exception exception)
            {
                OrderMessageText.Text = "合约目录加载失败: " + exception.Message;
            }
        }
        catch (Exception exception)
        {
            _source = "offline";
            StatusText.Text = "连接失败: " + exception.Message;
            if (_bars is null)
            {
                ShowScene(
                    "SYNTH.rb",
                    "1m",
                    GenerateBars(2_000),
                    "synthetic fallback");
            }
        }
    }

    private async Task LoadTradingAsync()
    {
        if (_trading is null) return;
        try
        {
            var accounts = await _trading.GetAccountsAsync();
            _account = string.IsNullOrWhiteSpace(accounts.Default) ? null : accounts.Default;
            var snapshot = await _trading.GetTradingSnapshotAsync(_account);
            _tradingBook.Apply(snapshot, snapshot: true);
        }
        catch (Exception exception)
        {
            OrderMessageText.Text = "交易快照不可用: " + exception.Message;
        }
    }

    private async Task LoadChartAsync(string symbol, string name, bool fit)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var targetPeriod = _periodLabel;
        var targetDuration = _durationNs;
        if (_marketData is null)
        {
            if (_bars is null)
            {
                var fallback = GenerateBars(2_000);
                ShowScene("SYNTH.rb", targetPeriod, fallback, "synthetic");
            }
            return;
        }

        try
        {
            var result = await _marketData.GetKlineAsync(symbol, targetDuration, 600);
            if (generation != Volatile.Read(ref _loadGeneration)) return;
            if (result.Bars.Count == 0) throw new InvalidOperationException("node returned zero bars");
            _symbol = symbol;
            _symbolName = name;
            _periodLabel = targetPeriod;
            _durationNs = targetDuration;
            ChartSymbolText.Text = symbol;
            ChartPeriodText.Text = targetPeriod;
            OrderSymbolText.Text = symbol;
            ShowScene(
                symbol,
                targetPeriod,
                result.Bars.Select(ToBar).ToArray(),
                result.FromCache ? "cache" : _source,
                fit);
            UpdateStreamSubscription();
        }
        catch (Exception exception)
        {
            if (generation != Volatile.Read(ref _loadGeneration)) return;
            if (_bars is null)
            {
                ShowScene("SYNTH.rb", targetPeriod, GenerateBars(2_000), "synthetic");
            }
            StatusText.Text = $"图表加载失败: {exception.Message}";
        }
    }

    private void ShowScene(
        string symbol,
        string period,
        IReadOnlyList<Bar> bars,
        string source,
        bool fit = true)
    {
        _source = source;
        _bars = bars.ToArray();
        _lastAppliedPrice = null;
        _symbol = symbol;
        var scene = BuildScene(symbol, period, _bars);
        Chart.SetScene(scene, fit);
        ChartQuoteText.Text = _bars.Length > 0 ? _bars[^1].Close.ToString("F1") : "";
        if (!fit) return;
        var decimals = _catalog?.Find(symbol)?.PriceDecs ?? 1;
        PriceBox.FormatString = "F" + Math.Clamp(decimals, 0, 4);
        PriceBox.Value = (decimal?)_bars[^1].Close;
    }

    private ChartScene BuildScene(string symbol, string period, IReadOnlyList<Bar> bars)
    {
        var closes = bars.Select(bar => bar.Close).ToArray();
        var ema20 = Ema.Calculate(20, closes);
        var ema60 = Ema.Calculate(60, closes);
        var rsi14 = Rsi.Calculate(14, closes);
        var decimals = _catalog?.Find(symbol)?.PriceDecs ?? 1;
        return new ChartScene
        {
            Symbol = symbol,
            PeriodLabel = period,
            PriceDecimals = Math.Clamp(decimals, 0, 4),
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
                new ChartSeries("ema20", "trend", "EMA20", ChartSeriesKind.Line, ema20, AppTheme.EmaFast, 1.2),
                new ChartSeries("ema60", "trend", "EMA60", ChartSeriesKind.Line, ema60, AppTheme.EmaSlow, 1.2),
                new ChartSeries("rsi14", "rsi", "RSI14", ChartSeriesKind.Line, rsi14, AppTheme.Oscillator, 1.2),
            ],
        };
    }

    private void StartStream()
    {
        if (_options is null) return;
        _stream = new MarketStreamClient(_options);
        _stream.StatusChanged += status => Volatile.Write(ref _streamStatusCode, (int)status);
        _stream.TradeDataReceived += (data, snapshot) => _tradingBook.Apply(data, snapshot);
        _stream.SetSubscription(
            StreamSymbols(),
            topics: ["account", "orders", "trades", "positions"]);
        _stream.Start();
    }

    private void UpdateStreamSubscription()
    {
        _stream?.SetSubscription(
            StreamSymbols(),
            topics: ["account", "orders", "trades", "positions"]);
    }

    private string[] StreamSymbols() =>
        _watchlist.Select(item => item.Symbol)
            .Append(_symbol)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private void OnAnimationFrame(TimeSpan timestamp)
    {
        if (!_frameLogEnabled) return;
        if (_lastFrameTimestamp is { } previous)
        {
            var milliseconds = (timestamp - previous).TotalMilliseconds;
            if (milliseconds is > 0 and < 1_000) _frameSamples.Enqueue(milliseconds);
        }
        _lastFrameTimestamp = timestamp;
        if (_frameClock.ElapsedMilliseconds >= 1_000 && _frameSamples.Count > 0)
        {
            var values = _frameSamples.OrderBy(value => value).ToArray();
            Console.WriteLine(
                $"FRAME p50={Percentile(values, 0.50):F2} p95={Percentile(values, 0.95):F2} "
                + $"p99={Percentile(values, 0.99):F2} max={values[^1]:F2} n={values.Length} "
                + $"size={Bounds.Width:F0}x{Bounds.Height:F0}");
            _frameSamples.Clear();
            _frameClock.Restart();
        }
        RequestAnimationFrame(OnAnimationFrame);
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

    private void OnTick()
    {
        if (!_loaded || _resizeSuspended) return;
        ApplyLiveQuote();
        RefreshBlotters();
        RefreshAccount();
        var stream = (MarketStreamStatus)Volatile.Read(ref _streamStatusCode);
        var metrics = Chart.LastMetrics;
        SetText(ConnectionText, stream switch
        {
            MarketStreamStatus.Online => "行情在线",
            MarketStreamStatus.Connecting => "连接中",
            _ => "行情离线",
        });
        SetText(
            StatusText,
            $"{_source} · {_viewModel.Positions.Count} 持仓 · {_viewModel.Orders.Count} 委托 · "
            + $"{_viewModel.Trades.Count} 成交 · 图表 {_bars?.Length ?? 0} bars");
        SetText(MetricsText, $"render {metrics.FrameMilliseconds:F2} ms · {_symbol}");
    }

    private void ApplyLiveQuote()
    {
        if (_stream is null || _bars is null || _bars.Length == 0) return;
        if (!_stream.Quotes.TryGet(_symbol, out var quote)
            || quote?.LastPrice is not double last
            || last <= 0)
        {
            return;
        }
        if (_lastAppliedPrice is double previous && Math.Abs(previous - last) < 1e-9) return;
        _lastAppliedPrice = last;
        var change = quote.PreSettlement is > 0
            ? (last - quote.PreSettlement.Value) / quote.PreSettlement.Value * 100
            : (double?)null;
        SetText(
            ChartQuoteText,
            change is null
                ? last.ToString("F1")
                : $"{last:F1}  {change:+0.00;-0.00;0.00}%");
        var bars = (Bar[])_bars.Clone();
        var lastBar = bars[^1];
        bars[^1] = lastBar with
        {
            Close = last,
            High = Math.Max(lastBar.High, last),
            Low = Math.Min(lastBar.Low, last),
        };
        _bars = bars;
        Chart.SetScene(BuildScene(_symbol, _periodLabel, bars), fit: false);
    }

    private void RefreshBlotters()
    {
        var snapshot = _tradingBook.Snapshot();
        var positions = new List<PositionRow>();
        foreach (var position in snapshot.Positions is null
                     ? Enumerable.Empty<PositionSnapshotDto>()
                     : snapshot.Positions.Values)
        {
            if (position.VolumeLong is > 0)
            {
                positions.Add(new PositionRow(
                    position.InstrumentId,
                    "多",
                    position.VolumeLong.Value,
                    position.VolumeLongToday ?? 0,
                    position.VolumeLongHis ?? 0,
                    position.OpenPriceLong ?? 0,
                    position.LastPrice ?? 0,
                    position.MarginLong ?? 0,
                    position.FloatProfitLong ?? 0,
                    position.PositionProfit ?? 0));
            }
            if (position.VolumeShort is > 0)
            {
                positions.Add(new PositionRow(
                    position.InstrumentId,
                    "空",
                    position.VolumeShort.Value,
                    position.VolumeShortToday ?? 0,
                    position.VolumeShortHis ?? 0,
                    position.OpenPriceShort ?? 0,
                    position.LastPrice ?? 0,
                    position.MarginShort ?? 0,
                    position.FloatProfitShort ?? 0,
                    position.PositionProfit ?? 0));
            }
        }
        Replace(_viewModel.Positions, positions);

        var orders = (snapshot.Orders is null
                ? Enumerable.Empty<OrderSnapshotDto>()
                : snapshot.Orders.Values)
            .OrderByDescending(order => order.InsertDateTime ?? 0)
            .Select(order => new OrderRow(
                order.OrderId,
                FormatTime(order.InsertDateTime),
                order.InstrumentId,
                DirectionText(order.Direction),
                OffsetText(order.Offset),
                order.LimitPrice ?? 0,
                order.VolumeOrign ?? 0,
                order.VolumeLeft ?? 0,
                OrderStatusText(order),
                PriceTypeText(order.PriceType),
                order.LastMsg ?? "",
                order.IsDead == true,
                order.IsError == true))
            .ToList();
        Replace(_viewModel.Orders, orders);
        var trades = (snapshot.Trades is null
                ? Enumerable.Empty<TradeSnapshotDto>()
                : snapshot.Trades.Values)
            .OrderByDescending(trade => trade.TradeDateTime ?? 0)
            .Select(trade => new TradeRow(
                trade.TradeId,
                trade.OrderId ?? "",
                FormatTime(trade.TradeDateTime),
                trade.InstrumentId,
                DirectionText(trade.Direction),
                OffsetText(trade.Offset),
                trade.Price ?? 0,
                trade.Volume ?? 0,
                trade.Commission ?? 0))
            .ToList();
        Replace(_viewModel.Trades, trades);
    }

    private void RefreshAccount()
    {
        var account = _tradingBook.Snapshot().Account;
        SetText(AccountBalanceText, FormatMoney(account?.Balance));
        SetText(AccountAvailableText, FormatMoney(account?.Available));
        SetText(AccountProfitText, FormatMoney(account?.FloatProfit));
    }

    internal TerminalViewModel ViewModel => _viewModel;
    internal ObservableCollection<WatchItem> WatchlistItems => _watchlist;
    internal QuoteSnapshot? CurrentQuote => LookupQuote(_symbol);
    internal QuoteSnapshot? LookupQuote(string symbol) =>
        _stream is not null && _stream.Quotes.TryGet(symbol, out var quote) ? quote : null;
    internal PositionSnapshotDto? CurrentPosition =>
        _tradingBook.Snapshot().Positions?.TryGetValue(_symbol, out var position) == true
            ? position
            : null;
    internal AccountSnapshotDto? CurrentAccount => _tradingBook.Snapshot().Account;

    internal ChartScene CreateChartSceneSnapshot()
    {
        return _bars is { Length: > 0 }
            ? BuildScene(_symbol, _periodLabel, _bars)
            : BuildScene("SYNTH.rb", _periodLabel, GenerateBars(2_000));
    }

    private void OnWorkspaceClick(object? sender, RoutedEventArgs e) => OpenWorkspace();

    private void OpenWorkspace()
    {
        if (_workspaceWindow is { IsVisible: true })
        {
            _workspaceWindow.Activate();
            return;
        }
        _workspaceWindow = new WorkspaceWindow(new WorkspaceContext
        {
            ViewModel = _viewModel,
            Watchlist = _watchlist,
            SceneProvider = CreateChartSceneSnapshot,
            SymbolProvider = () => _symbol,
            QuoteProvider = () => CurrentQuote,
            QuoteLookup = LookupQuote,
            PositionProvider = () => CurrentPosition,
            AccountProvider = () => CurrentAccount,
            OpenSymbol = (symbol, name) => _ = OpenSymbolAsync(symbol, name),
            ResolveSymbol = ResolveSymbolAsync,
            SubmitOrder = SubmitOrderRequestCoreAsync,
            PreflightOrder = PreflightOrderCoreAsync,
            CancelOrder = CancelOrderCoreAsync,
            CancelAllOrders = CancelAllOrdersCoreAsync,
            FlattenPositions = FlattenPositionsCoreAsync,
            ReversePosition = ReversePositionCoreAsync,
            RollPosition = RollPositionCoreAsync,
        });
        _workspaceWindow.Closed += (_, _) => _workspaceWindow = null;
        _workspaceWindow.Show();
    }

    private async void OnBuyClick(object? sender, RoutedEventArgs e) => await PlaceOrderAsync("BUY");
    private async void OnSellClick(object? sender, RoutedEventArgs e) => await PlaceOrderAsync("SELL");

    private async Task PlaceOrderAsync(string direction)
    {
        var price = (double)(PriceBox.Value ?? 0);
        var volume = (long)(VolumeBox.Value ?? 0);
        if (price <= 0 || volume <= 0)
        {
            OrderMessageText.Text = "请输入有效价格和手数";
            return;
        }
        var offset = OffsetBox.SelectedIndex switch
        {
            1 => "CLOSE",
            2 => "CLOSETODAY",
            3 => "CLOSEYESTERDAY",
            _ => "OPEN",
        };
        var result = await SubmitOrderCoreAsync(direction, price, volume, offset);
        OrderMessageText.Text = result.Message;
    }

    internal async Task<(bool Success, string Message)> SubmitOrderCoreAsync(
        string direction,
        double price,
        long volume,
        string offset)
    {
        var request = new InsertOrderRequestDto
        {
            InstrumentId = _symbol,
            ExchangeId = _catalog?.Find(_symbol)?.ExchangeId,
            Direction = direction,
            Offset = offset,
            PriceType = "LIMIT",
            LimitPrice = price,
            Volume = volume,
        };
        return await SubmitOrderRequestCoreAsync(request);
    }

    internal async Task<(bool Success, string Message)> SubmitOrderRequestCoreAsync(
        InsertOrderRequestDto request)
    {
        if (_trading is null || _bars is null || _bars.Length == 0)
        {
            return (false, "交易未连接");
        }
        if (request.LimitPrice < 0 || request.Volume <= 0)
        {
            return (false, "请输入有效价格和手数");
        }
        try
        {
            request = request with
            {
                InstrumentId = string.IsNullOrWhiteSpace(request.InstrumentId)
                    ? _symbol
                    : request.InstrumentId,
                ExchangeId = request.ExchangeId ?? _catalog?.Find(_symbol)?.ExchangeId,
            };
            var result = await _trading.InsertOrderAsync(request, _account);
            var message = result.Success == true
                ? $"已报单 {result.OrderId}"
                : result.Error ?? "下单失败";
            if (result.Success == true)
            {
                var snapshot = await _trading.GetTradingSnapshotAsync(_account);
                _tradingBook.Apply(snapshot, snapshot: true);
            }
            return (result.Success == true, message);
        }
        catch (Exception exception)
        {
            return (false, "下单失败: " + exception.Message);
        }
    }

    internal async Task<PreInsertCheckDto> PreflightOrderCoreAsync(InsertOrderRequestDto request)
    {
        if (_trading is null) throw new InvalidOperationException("交易未连接");
        request = request with
        {
            InstrumentId = string.IsNullOrWhiteSpace(request.InstrumentId)
                ? _symbol
                : request.InstrumentId,
            ExchangeId = request.ExchangeId ?? _catalog?.Find(_symbol)?.ExchangeId,
        };
        return await _trading.PreInsertOrderAsync(request, _account);
    }

    private async void OnCancelOrderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OrderRow row }) return;
        var result = await CancelOrderCoreAsync(row.OrderId);
        OrderMessageText.Text = result.Message;
    }

    internal async Task<(bool Success, string Message)> CancelOrderCoreAsync(string orderId)
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.CancelOrderAsync(orderId, _account);
            var message = result.Success == true
                ? $"已撤单 {orderId}"
                : result.Error ?? "撤单失败";
            if (result.Success == true)
            {
                var snapshot = await _trading.GetTradingSnapshotAsync(_account);
                _tradingBook.Apply(snapshot, snapshot: true);
            }
            return (result.Success == true, message);
        }
        catch (Exception exception)
        {
            return (false, "撤单失败: " + exception.Message);
        }
    }

    internal async Task<(bool Success, string Message)> CancelAllOrdersCoreAsync()
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.CancelAllOrdersAsync(_account);
            var snapshot = await _trading.GetTradingSnapshotAsync(_account);
            _tradingBook.Apply(snapshot, snapshot: true);
            return (result.Success == true,
                result.Success == true
                    ? $"已提交全撤：{result.OrderIds?.Count ?? 0} 笔"
                    : result.Errors?.FirstOrDefault() ?? result.Error ?? "全撤失败");
        }
        catch (Exception exception)
        {
            return (false, "全撤失败: " + exception.Message);
        }
    }

    internal async Task<(bool Success, string Message)> ReversePositionCoreAsync(string symbol)
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.ReversePositionAsync(symbol, _account);
            var snapshot = await _trading.GetTradingSnapshotAsync(_account);
            _tradingBook.Apply(snapshot, snapshot: true);
            return (result.Success == true,
                result.Success == true
                    ? $"已提交反手：{symbol}"
                    : result.Errors?.FirstOrDefault() ?? result.Error ?? "反手失败");
        }
        catch (Exception exception)
        {
            return (false, "反手失败: " + exception.Message);
        }
    }

    internal async Task<(bool Success, string Message)> RollPositionCoreAsync(
        RollPositionRequestDto request)
    {
        if (_trading is null) return (false, "交易未连接");
        if (string.IsNullOrWhiteSpace(request.FromSymbol) || string.IsNullOrWhiteSpace(request.ToSymbol))
            return (false, "移仓需要源合约和目标合约");
        if (request.Volume <= 0) return (false, "移仓手数必须大于 0");
        try
        {
            var result = await _trading.RollPositionAsync(
                request.FromSymbol,
                request.ToSymbol,
                request.Volume,
                _account);
            var snapshot = await _trading.GetTradingSnapshotAsync(_account);
            _tradingBook.Apply(snapshot, snapshot: true);
            return (result.Success == true,
                result.Success == true
                    ? $"已提交移仓：{request.FromSymbol} → {request.ToSymbol} {request.Volume} 手"
                    : result.Errors?.FirstOrDefault() ?? result.Error ?? "移仓失败");
        }
        catch (Exception exception)
        {
            return (false, "移仓失败: " + exception.Message);
        }
    }

    internal async Task<(bool Success, string Message)> FlattenPositionsCoreAsync(string? symbol)
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.FlattenPositionsAsync(symbol, _account);
            var snapshot = await _trading.GetTradingSnapshotAsync(_account);
            _tradingBook.Apply(snapshot, snapshot: true);
            return (result.Success == true,
                result.Success == true
                    ? $"已提交平仓：{result.OrderIds?.Count ?? 0} 笔"
                    : result.Errors?.FirstOrDefault() ?? result.Error ?? "平仓失败");
        }
        catch (Exception exception)
        {
            return (false, "平仓失败: " + exception.Message);
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.T && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            AppTheme.Toggle();
            e.Handled = true;
        }
    }

    private void OnThemeClick(object? sender, RoutedEventArgs e) => AppTheme.Toggle();

    private void OnThemeChanged()
    {
        ThemeButton.Content = AppTheme.IsLight ? "深色" : "浅色";
        Chart.Palette = AppTheme.Chart;
        if (_bars is { Length: > 0 })
        {
            Chart.SetScene(BuildScene(_symbol, _periodLabel, _bars), fit: false);
        }
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingSearch) return;
        _pendingSearchText = SearchBox.Text ?? "";
        Interlocked.Increment(ref _searchGeneration);
        _searchTimer.Stop();
        if (_pendingSearchText.Length == 0)
        {
            _updatingSearch = true;
            _searchResults.Clear();
            _updatingSearch = false;
            return;
        }
        _searchTimer.Start();
    }

    private async Task RunSearchAsync(string query)
    {
        if (_updatingSearch || _catalog is not { IsReady: true }) return;
        var generation = Interlocked.Increment(ref _searchGeneration);
        IReadOnlyList<InstrumentSearchResult> results;
        try
        {
            results = await Task.Run(() => _catalog.Search(query, 20));
        }
        catch
        {
            return;
        }
        if (generation != Volatile.Read(ref _searchGeneration)) return;
        _updatingSearch = true;
        _searchResults.Clear();
        foreach (var result in results) _searchResults.Add(result);
        _updatingSearch = false;
    }

    private void OnSearchSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingSearch || SearchBox.SelectedItem is not InstrumentSearchResult result) return;
        _searchTimer.Stop();
        Interlocked.Increment(ref _searchGeneration);
        _updatingSearch = true;
        SearchBox.SelectedItem = null;
        SearchBox.Text = "";
        _searchResults.Clear();
        _updatingSearch = false;
        _ = OpenSymbolAsync(result.Instrument.InstrumentId, result.Instrument.Name);
    }

    private void OnWatchlistSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressWatchSelection) return;
        if (Watchlist.SelectedItem is not WatchItem item || item.Symbol == _symbol) return;
        _ = OpenSymbolAsync(item.Symbol, item.Name);
    }

    private void OnPeriodChanged(object? sender, SelectionChangedEventArgs e)
    {
        var index = Math.Clamp(PeriodBox.SelectedIndex, 0, _periodLabels.Length - 1);
        _periodLabel = _periodLabels[index];
        _durationNs = _periodDurations[index];
        if (_loaded && _bars is not null)
        {
            _ = LoadChartAsync(_symbol, _symbolName, fit: true);
        }
    }

    internal async Task<InstrumentSearchResult?> ResolveSymbolAsync(string query)
    {
        if (_catalog is not { IsReady: true } || string.IsNullOrWhiteSpace(query)) return null;
        try
        {
            var results = await Task.Run(() => _catalog.Search(query, 1));
            return results.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private async Task OpenSymbolAsync(string symbol, string name)
    {
        AddWatchlist(symbol, name);
        await LoadChartAsync(symbol, name, fit: true);
        SelectWatchlist(symbol);
    }

    private void SelectWatchlist(string symbol)
    {
        var item = _watchlist.FirstOrDefault(candidate => candidate.Symbol == symbol);
        if (item is null) return;
        _suppressWatchSelection = true;
        Watchlist.SelectedItem = item;
        _suppressWatchSelection = false;
    }

    private void AddWatchlist(string symbol, string name)
    {
        if (_watchlist.Any(item => item.Symbol == symbol)) return;
        _watchlist.Add(new WatchItem(symbol, name));
        WatchlistCountText.Text = _watchlist.Count.ToString();
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> rows)
    {
        if (target.Count == rows.Count && target.SequenceEqual(rows)) return;
        target.Clear();
        foreach (var row in rows) target.Add(row);
    }

    private static string DirectionText(string? direction) => direction switch
    {
        "BUY" => "买",
        "SELL" => "卖",
        _ => direction ?? "",
    };

    private static string OffsetText(string? offset) => offset switch
    {
        "OPEN" => "开",
        "CLOSE" => "平",
        "CLOSETODAY" => "平今",
        "CLOSEYESTERDAY" => "平昨",
        _ => offset ?? "",
    };

    private static string PriceTypeText(string? priceType) => priceType switch
    {
        "LIMIT" => "限价",
        "MARKET" => "市价",
        "BEST" => "对价",
        null or "" => "",
        _ => priceType,
    };

    private static string OrderStatusText(OrderSnapshotDto order)
    {
        if (order.IsError == true) return "错误";
        if (order.IsDead != true) return "活动";
        if ((order.VolumeLeft ?? 0) <= 0) return "全部成交";
        if (order.LastMsg?.Contains('撤') == true) return "已撤单";
        return "已结束";
    }

    private static string FormatTime(long? timestamp)
    {
        if (timestamp is null or 0) return "--";
        var ms = TqTime.ToMilliseconds(timestamp.Value);
        if (ms < 946_684_800_000) return "--";
        return DateTimeOffset.FromUnixTimeMilliseconds(ms)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("MM-dd HH:mm:ss");
    }

    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    private static string FormatMoney(double? value) =>
        value is null || double.IsNaN(value.Value) || double.IsInfinity(value.Value)
            ? "--"
            : value.Value.ToString("N2");

    private static Bar ToBar(KlineBarDto bar) =>
        new(
            TqTime.ToMilliseconds(bar.DateTime),
            bar.Open,
            bar.High,
            bar.Low,
            bar.Close,
            bar.Volume);

    private static Bar[] GenerateBars(int count)
    {
        var bars = new Bar[count];
        var random = new Random(7);
        var started = DateTimeOffset.UtcNow.AddMinutes(-count).ToUnixTimeMilliseconds();
        var previous = 3_800d;
        for (var index = 0; index < count; index++)
        {
            var drift = Math.Sin(index / 90d) * 0.35 + (random.NextDouble() - 0.5) * 2.2;
            var open = previous;
            var close = Math.Max(10, open + drift);
            var high = Math.Max(open, close) + random.NextDouble() * 1.4;
            var low = Math.Min(open, close) - random.NextDouble() * 1.4;
            bars[index] = new Bar(started + index * 60_000L, open, high, low, close, 120 + random.NextInt64(0, 7_500));
            previous = close;
        }
        return bars;
    }
}
