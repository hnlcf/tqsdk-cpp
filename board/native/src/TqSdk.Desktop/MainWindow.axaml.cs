using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TqSdk.Cache;
using TqSdk.Catalog;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.Layout;
using TqSdk.Indicators;
using TqSdk.MarketData;
using TqSdk.MarketData.Client;
using TqSdk.Trading.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 主窗口：组合 node REST/WS、合约目录、图表、下单与自定义工作区。
/// 启动/数据流/关键方法索引见 board/docs/NATIVE_CODE_MAP.md。
///
/// 后续拆分方向（避免继续膨胀）：
/// - ChartViewController：周期/Pane 配置/BuildScene；
/// - TradingController：交易写操作与 snapshot 收敛；
/// - WorkspaceHost：独立窗口/标签页宿主。
/// </summary>
public partial class MainWindow : Window
{
    private readonly TerminalViewModel _viewModel = new();
    private readonly TradingBook _tradingBook = new();
    private readonly ObservableCollection<WatchItem> _watchlist = [];
    private readonly WatchlistStore _watchlistStore = new();
    private WatchItem? _watchDragItem;
    private Point _watchDragStart;
    private bool _watchDragging;
    private readonly ObservableCollection<InstrumentSearchResult> _searchResults = [];

    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _searchTimer;
    private TqSdkConnectionOptions? _options;
    private TqSdkRestClient? _rest;
    private TqSdkTradingClient? _trading;
    private MarketStreamClient? _stream;
    private LocalMarketCache? _cache;
    private CatalogRepository? _catalog;
    private MarketDataRepository? _marketData;
    private Bar[]? _bars;
    private string _symbol = "KQ.i@DCE.m";
    private string _symbolName = "豆粕";
    private string _periodLabel = "1d";
    private long _durationNs = 86_400_000_000_000;
    private string? _account;
    private string _source = "initializing";
    private double? _lastAppliedPrice;
    private readonly HashSet<string> _liveQuoteLogged = new(StringComparer.Ordinal);
    private int _streamStatusCode = (int)MarketStreamStatus.Offline;
    private string _streamSubscriptionSignature = "";
    private readonly bool _frameLogEnabled;
    private readonly MainTradePanelFactory _tradePanelFactory;
    private readonly PanelLayoutView _tradePanelLayout;
    private readonly PageLayout _tradePage;
    private readonly PanelLayoutView _mainPageLayout;
    private readonly PageLayout _mainPage;
    private WorkspaceDockFactory? _tradeBlotterComponents;
    private readonly string _tradeLayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "tqsdk", "board", "trade-layout.json");
    private readonly string _mainLayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "tqsdk", "board", "trade-page-layout.json");
    private bool _tradePanelCollapsed;
    private readonly Queue<double> _frameSamples = new();
    private readonly System.Diagnostics.Stopwatch _frameClock = new();
    private TimeSpan? _lastFrameTimestamp;
    private bool _updatingSearch;
    private bool _suppressWatchSelection;
    private bool _loaded;
    private WorkspaceView? _workspaceView;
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
        ContractTable.ItemsSource = _contractRows;
        _optionTQuote = new OptionTQuoteControl(symbol =>
        {
            MainTabs.SelectedIndex = 0;
            _ = OpenSymbolAsync(symbol, symbol);
        });
        OptionTQuoteHost.Content = _optionTQuote;
        _tradePanelFactory = new MainTradePanelFactory(CreateWorkspaceContext());
        _tradeBlotterComponents = new WorkspaceDockFactory(CreateWorkspaceContext());
        TradeBlotterHost.Content = _tradeBlotterComponents.CreateBlotterContent();
        _tradePage = LoadTradeRightLayout();
        _tradePanelLayout = new PanelLayoutView(
            _tradePage,
            _tradePanelFactory,
            () => new PanelLayoutNode { Component = "quote", Title = "行情信息" },
            new PanelLayoutTheme
            {
                Separator = AppTheme.PanelSeparator,
                Border = AppTheme.Border,
                Text = AppTheme.Text,
                Button = AppTheme.Button,
            });
        _tradePanelLayout.LayoutChanged += (_, _) => SaveTradeRightLayout();
        TradeRightLayoutHost.Content = _tradePanelLayout;
        SaveTradeRightLayout();
        foreach (var control in new Control[]
                 {
                     WatchlistBorder, ChartBorder, TradeRightBorder, TradePanelBorder,
                 })
        {
            TradeLayoutGrid.Children.Remove(control);
        }
        _mainPage = LoadMainPageLayout();
        var mainFactory = new MainPagePanelFactory(
            WatchlistBorder,
            ChartBorder,
            TradeRightBorder,
            TradePanelBorder,
            _tradeBlotterComponents);
        _mainPageLayout = new PanelLayoutView(
            _mainPage,
            mainFactory,
            () => new PanelLayoutNode { Component = "chart", Title = "图表" },
            new PanelLayoutTheme
            {
                Separator = AppTheme.PanelSeparator,
                Border = AppTheme.Border,
                Text = AppTheme.Text,
                Button = AppTheme.Button,
            });
        _mainPageLayout.LayoutChanged += (_, _) => SaveMainPageLayout();
        TradePageLayoutHost.Content = _mainPageLayout;
        SaveMainPageLayout();
        _workspaceView = new WorkspaceView(CreateWorkspaceContext());
        WorkspaceHost.Content = _workspaceView;
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_PANEL_SPLIT") == "1")
        {
            DispatcherTimer.RunOnce(
                () => _tradePanelLayout.SplitPanel("tape", SplitOrientation.Vertical),
                TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_TRADE_SPLIT") == "1")
        {
            DispatcherTimer.RunOnce(
                () => _mainPageLayout.SplitPanel("trade", SplitOrientation.Horizontal),
                TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_PANEL_FLOAT") == "1")
        {
            DispatcherTimer.RunOnce(
                () => _tradePanelLayout.FloatPanel("quote"),
                TimeSpan.FromSeconds(2));
        }
        var savedWatchlist = _watchlistStore.Load();
        if (savedWatchlist.Count > 0)
        {
            foreach (var entry in savedWatchlist)
            {
                _watchlist.Add(new WatchItem(entry.Symbol, entry.Name));
            }
        }
        else
        {
            foreach (var item in new[]
                     {
                         new WatchItem("KQ.i@CFFEX.IF", "沪深"),
                         new WatchItem("KQ.i@CZCE.SA", "纯碱"),
                         new WatchItem("KQ.i@SHFE.ru", "橡胶"),
                         new WatchItem("KQ.i@DCE.m", "豆粕"),
                     })
            {
                _watchlist.Add(item);
            }
            _watchlistStore.Save(_watchlist);
        }
        WatchlistCountText.Text = _watchlist.Count.ToString();
        _watchlist.CollectionChanged += (_, _) =>
        {
            WatchlistCountText.Text = _watchlist.Count.ToString();
            _watchlistStore.Save(_watchlist);
            UpdateStreamSubscription();
        };
        BuildPeriodStrip();
        BuildPaneMenu();
        Chart.PaneResizeRequested += (_, args) => ResizeChartPanes(args.Heights);
        Chart.PeriodStepRequested += (_, direction) => StepPeriod(direction);
        Chart.HistoryRequested += async (_, _) => await LoadOlderBarsAsync();
        TradeBlotterHost.AddHandler(
            PointerPressedEvent,
            OnPositionsPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        Watchlist.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnWatchlistWheel,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        Watchlist.AddHandler(
            PointerPressedEvent,
            OnWatchlistPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        Watchlist.AddHandler(
            PointerMovedEvent,
            OnWatchlistPointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        Watchlist.AddHandler(
            PointerReleasedEvent,
            OnWatchlistPointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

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
        _contractSearchTimer.Tick += (_, _) =>
        {
            _contractSearchTimer.Stop();
            RefreshContractList(ContractSearchBox.Text ?? "");
        };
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
            SaveTradeRightLayout();
            if (_workspaceView is not null) await _workspaceView.SaveNowAsync();
            if (_stream is not null) await _stream.DisposeAsync();
            _trading?.Dispose();
            _rest?.Dispose();
            _cache?.Dispose();
        };
    }

    /// <summary>
    /// 启动入口：建立 REST/交易/缓存/目录客户端，加载账户与首屏 K 线，
    /// 然后启动 WS。任一阶段失败都会记录日志并保留可诊断的 UI 状态，
    /// 不再生成合成 K 线掩盖连接问题。
    /// </summary>
    // ---- 启动与连接 -------------------------------------------------------
    private async Task LoadAsync()
    {
        var baseUrl = Environment.GetEnvironmentVariable("TQSDK_NODE_URL")
            ?? "http://127.0.0.1:18081";
        var token = Environment.GetEnvironmentVariable("TQSDK_NODE_TOKEN");
        AppLog.Info("Connect", $"node base url = {baseUrl}, token={(string.IsNullOrWhiteSpace(token) ? "none" : "set")}");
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
            AppLog.Info("Connect", "REST/WS/trading clients initialized");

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
                AppLog.Info("Catalog", $"loaded {catalog.InstrumentCount:N0} instruments, fromApi={catalog.FromApi}");
                RefreshContractList("");
                await LoadOptionProductsAsync();
            }
            catch (Exception exception)
            {
                StatusText.Text = "合约目录加载失败: " + exception.Message;
                AppLog.Warn("Catalog", "catalog load failed", exception);
            }
        }
        catch (Exception exception)
        {
            _source = "offline";
            StatusText.Text = "连接失败: " + exception.Message;
            AppLog.Error("Connect", "initialization failed", exception);
            if (_bars is null)
            {
                ShowScene(_symbol, _periodLabel, [], "offline");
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
            AppLog.Info(
                "Trading",
                $"snapshot account={_account ?? "<default>"} positions={snapshot.Positions?.Count ?? 0} "
                + $"orders={snapshot.Orders?.Count ?? 0} trades={snapshot.Trades?.Count ?? 0}");
        }
        catch (Exception exception)
        {
            StatusText.Text = "交易快照不可用: " + exception.Message;
            AppLog.Warn("Trading", "trading snapshot unavailable", exception);
        }
    }

    /// <summary>
    /// 拉取/复用 K 线并替换图表场景。generation 用于丢弃用户快速切换后
    /// 已经过期的异步结果；结果同时更新 DataSourceText（实时/缓存/离线）。
    /// </summary>
    private void StartStream()
    {
        if (_options is null) return;
        _stream = new MarketStreamClient(_options);
        _stream.StatusChanged += status =>
        {
            var previous = Interlocked.Exchange(ref _streamStatusCode, (int)status);
            if (previous != (int)status)
            {
                AppLog.Info("MarketStream", $"status {previous} -> {(int)status} ({status})");
            }
        };
        _stream.TradeDataReceived += (data, snapshot) =>
        {
            _tradingBook.Apply(data, snapshot);
            if (AppLog.IsEnabled(LogLevel.Debug))
            {
                AppLog.Debug(
                    "Trading",
                    $"stream update snapshot={snapshot} positions={data.Positions?.Count ?? 0} "
                    + $"orders={data.Orders?.Count ?? 0} trades={data.Trades?.Count ?? 0}");
            }
        };
        _stream.SetSubscription(
            StreamSymbols(),
            topics: ["account", "orders", "trades", "positions"]);
        _stream.Start();
        AppLog.Info("MarketStream", $"started subscriptions={StreamSymbols().Length} symbols");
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
            .Concat(_optionSymbols)
            .Concat(_tradingBook.Snapshot().Positions?.Keys ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// 持仓/期权列表变化后增量同步 WS 订阅，避免每次 OnTick 都发订阅帧。
    /// </summary>
    private void RefreshStreamSubscriptionIfChanged()
    {
        var symbols = StreamSymbols();
        var signature = string.Join('|', symbols.OrderBy(value => value, StringComparer.Ordinal));
        if (signature == _streamSubscriptionSignature) return;
        _streamSubscriptionSignature = signature;
        UpdateStreamSubscription();
        AppLog.Info("MarketStream", $"subscription updated symbols={symbols.Length}");
    }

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
        foreach (var item in _watchlist) item.Update(LookupQuote(item.Symbol));
        var currentQuote = LookupQuote(_symbol);
        _tradePanelFactory.Update(currentQuote);
        _tradeBlotterComponents?.RefreshCharts();
        RefreshBlotters();
        RefreshAccount();
        UpdateOptionQuotes();
        RefreshStreamSubscriptionIfChanged();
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

    // ---- 交易快照、持仓/委托/成交行 ---------------------------------------
    private void RefreshBlotters()
    {
        var snapshot = _tradingBook.Snapshot();
        var positions = new List<PositionRow>();
        foreach (var position in snapshot.Positions is null
                     ? Enumerable.Empty<PositionSnapshotDto>()
                     : snapshot.Positions.Values)
        {
            var quote = LookupQuote(position.InstrumentId);
            var lastPrice = quote?.LastPrice ?? position.LastPrice ?? 0;
            var volumeMultiple = position.VolumeMultiple ?? 1;
            if (position.VolumeLong is > 0)
            {
                var open = position.OpenPriceLong ?? 0;
                var profit = lastPrice > 0 && open > 0
                    ? (lastPrice - open) * position.VolumeLong.Value * volumeMultiple
                    : position.FloatProfitLong ?? 0;
                positions.Add(new PositionRow(
                    position.InstrumentId,
                    "多",
                    position.VolumeLong.Value,
                    position.VolumeLongToday ?? 0,
                    position.VolumeLongHis ?? 0,
                    open,
                    lastPrice,
                    position.MarginLong ?? 0,
                    profit,
                    position.PositionProfit ?? 0));
            }
            if (position.VolumeShort is > 0)
            {
                var open = position.OpenPriceShort ?? 0;
                var profit = lastPrice > 0 && open > 0
                    ? (open - lastPrice) * position.VolumeShort.Value * volumeMultiple
                    : position.FloatProfitShort ?? 0;
                positions.Add(new PositionRow(
                    position.InstrumentId,
                    "空",
                    position.VolumeShort.Value,
                    position.VolumeShortToday ?? 0,
                    position.VolumeShortHis ?? 0,
                    open,
                    lastPrice,
                    position.MarginShort ?? 0,
                    profit,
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

    // ---- 自定义工作区窗口 -------------------------------------------------
    private void OnWorkspaceClick(object? sender, RoutedEventArgs e) => OpenWorkspace();

    private void OnAddTradeQuoteClick(object? sender, RoutedEventArgs e) =>
        AddTradePanel("quote", "行情信息");

    private void OnAddTradeTapeClick(object? sender, RoutedEventArgs e) =>
        AddTradePanel("tape", "分笔成交");

    private void OnAddTradeBookClick(object? sender, RoutedEventArgs e) =>
        AddTradePanel("order-book", "盘口");

    private void OnAddTradeTicketClick(object? sender, RoutedEventArgs e) =>
        AddTradePanel("order-ticket", "三键下单");

    private void AddTradePanel(string component, string title)
    {
        _tradePanelLayout.AddPanel(new PanelLayoutNode { Component = component, Title = title });
        SaveTradeRightLayout();
        AppLog.Info("Panel", $"trade panel added {component}");
    }

    private PageLayout LoadMainPageLayout()
    {
        try
        {
            if (File.Exists(_mainLayoutPath))
            {
                var restored = PageLayout.FromJson(File.ReadAllText(_mainLayoutPath));
                if (restored?.Root is not null)
                {
                    AppLog.Info("Panel", "main page layout restored");
                    return restored;
                }
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("Panel", "main page layout load failed; using default", exception);
        }
        static PanelLayoutNode Panel(string id, string component, string title) => new()
        {
            Id = id,
            Component = component,
            Title = title,
        };
        return new PageLayout
        {
            Id = "main-trade",
            Name = "交易首页",
            Root = new SplitLayoutNode
            {
                Orientation = SplitOrientation.Horizontal,
                Children =
                {
                    new LayoutChild { Node = Panel("watchlist", "watchlist", "自选"), Weight = 0.24 },
                    new LayoutChild
                    {
                        Node = new SplitLayoutNode
                        {
                            Orientation = SplitOrientation.Vertical,
                            Children =
                            {
                                new LayoutChild { Node = Panel("chart", "chart", "图表"), Weight = 0.70 },
                                new LayoutChild { Node = Panel("trade", "trade", "交易面板"), Weight = 0.30 },
                            },
                        },
                        Weight = 0.54,
                    },
                    new LayoutChild { Node = Panel("right", "right", "右侧"), Weight = 0.22 },
                },
            },
        };
    }

    private void SaveMainPageLayout()
    {
        try
        {
            var directory = Path.GetDirectoryName(_mainLayoutPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_mainLayoutPath, _mainPage.ToJson());
        }
        catch (Exception exception)
        {
            AppLog.Warn("Panel", "main page layout save failed", exception);
        }
    }

    private PageLayout LoadTradeRightLayout()
    {
        try
        {
            if (File.Exists(_tradeLayoutPath))
            {
                var restored = PageLayout.FromJson(File.ReadAllText(_tradeLayoutPath));
                if (restored?.Root is not null)
                {
                    AppLog.Info("Panel", $"trade layout restored {restored.Id}");
                    return restored;
                }
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("Panel", "trade layout load failed; using default", exception);
        }

        static PanelLayoutNode Panel(string id, string component, string title) => new()
        {
            Id = id,
            Component = component,
            Title = title,
        };
        return new PageLayout
        {
            Id = "trade-right",
            Name = "交易右栏",
            Root = new SplitLayoutNode
            {
                Orientation = SplitOrientation.Vertical,
                Children =
                {
                    new LayoutChild { Node = Panel("quote", "quote", "行情信息"), Weight = 0.24 },
                    new LayoutChild { Node = Panel("tape", "tape", "分笔成交"), Weight = 0.18 },
                    new LayoutChild { Node = Panel("book", "order-book", "盘口"), Weight = 0.31 },
                    new LayoutChild { Node = Panel("ticket", "order-ticket", "三键下单"), Weight = 0.27 },
                },
            },
        };
    }

    private void SaveTradeRightLayout()
    {
        try
        {
            var directory = Path.GetDirectoryName(_tradeLayoutPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_tradeLayoutPath, _tradePage.ToJson());
        }
        catch (Exception exception)
        {
            AppLog.Warn("Panel", "trade layout save failed", exception);
        }
    }

    private async void OnNewWorkspaceTabClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var store = new WorkspacePageStore();
            await store.LoadAsync();
            var page = await store.CreatePageAsync($"自定义 {store.Pages.Count + 1}");
            var view = new WorkspaceView(CreateWorkspaceContext(), page.Id, showToolbar: false);
            var tab = new TabItem
            {
                Header = page.Name,
                Content = view,
            };
            MainTabs.Items.Add(tab);
            MainTabs.SelectedItem = tab;
            AppLog.Info("Workspace", $"top-level tab created '{page.Name}'");
        }
        catch (Exception exception)
        {
            StatusText.Text = "新建标签失败: " + exception.Message;
            AppLog.Error("Workspace", "new top-level tab failed", exception);
        }
    }

    private void OpenWorkspace()
    {
        MainTabs.SelectedIndex = 3;
        AppLog.Info("Workspace", "workspace tab selected");
    }

    /// <summary>
    /// 工作区组件需要的只读/交易回调集合；主窗口标签和独立窗口共用。
    /// </summary>
    internal WorkspaceContext CreateWorkspaceContext() => new()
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
        StepPeriod = StepPeriod,
        ResizeChartPanes = ResizeChartPanes,
        SubmitOrder = SubmitOrderRequestCoreAsync,
        PreflightOrder = PreflightOrderCoreAsync,
        CancelOrder = CancelOrderCoreAsync,
        CancelAllOrders = CancelAllOrdersCoreAsync,
        FlattenPositions = FlattenPositionsCoreAsync,
        ReversePosition = ReversePositionCoreAsync,
        RollPosition = RollPositionCoreAsync,
    };

    private void OnPositionsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var source = e.Source as Control;
        while (source is not null && source.DataContext is not PositionRow)
        {
            source = source.Parent as Control;
        }
        if (source?.DataContext is not PositionRow row || row.Symbol == _symbol) return;
        var name = _catalog?.Find(row.Symbol)?.Name ?? row.Symbol;
        AppLog.Info("Trading", $"position row clicked -> {row.Symbol}");
        _ = OpenSymbolAsync(row.Symbol, name);
    }

    private void OnToggleTradePanelClick(object? sender, RoutedEventArgs e) => ToggleTradePanel();

    private void ToggleTradePanel()
    {
        _tradePanelCollapsed = !_tradePanelCollapsed;
        _mainPageLayout.SetCollapsed("trade", _tradePanelCollapsed);
        AppLog.Info("Panel", $"trade panel {(_tradePanelCollapsed ? "collapsed" : "expanded")}");
    }

    private void OnFloatTradePanelClick(object? sender, RoutedEventArgs e)
    {
        if (_mainPageLayout.FloatPanel("trade"))
        {
            AppLog.Info("Panel", "trade panel floated");
        }
    }

    internal async Task<(bool Success, string Message)> SubmitOrderCoreAsync(
        string direction,
        double price,
        long volume,
        string offset,
        string priceType = "LIMIT")
    {
        var request = new InsertOrderRequestDto
        {
            InstrumentId = _symbol,
            ExchangeId = _catalog?.Find(_symbol)?.ExchangeId,
            Direction = direction,
            Offset = offset,
            PriceType = priceType,
            LimitPrice = price,
            Volume = volume,
        };
        return await SubmitOrderRequestCoreAsync(request);
    }

    /// <summary>
    /// 交易写操作统一入口：补齐 instrument/exchange，调用 REST，成功后重拉
    /// snapshot 让表格与账户在同一帧收敛。所有结果写入 Trading 日志。
    /// </summary>
    // ---- 交易写操作：统一从 MainWindow 进入，便于日志与 snapshot 收敛 ----
    internal async Task<(bool Success, string Message)> SubmitOrderRequestCoreAsync(
        InsertOrderRequestDto request)
    {
        if (_trading is null || _bars is null || _bars.Length == 0)
        {
            return (false, "交易未连接");
        }
        if (request.Volume <= 0
            || (request.LimitPrice <= 0 && request.PriceType is not ("ANY" or "FIVELEVEL")))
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
            AppLog.Info(
                "Trading",
                $"insert {request.InstrumentId} {request.Direction}/{request.Offset} "
                + $"vol={request.Volume} price={request.LimitPrice} ok={result.Success} "
                + $"order={result.OrderId ?? "-"} msg={message}");
            if (result.Success == true)
            {
                var snapshot = await _trading.GetTradingSnapshotAsync(_account);
                _tradingBook.Apply(snapshot, snapshot: true);
            }
            return (result.Success == true, message);
        }
        catch (Exception exception)
        {
            AppLog.Error("Trading", "insert order failed", exception);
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
        StatusText.Text = result.Message;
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
            AppLog.Info("Trading", $"cancel {orderId} ok={result.Success} msg={message}");
            if (result.Success == true)
            {
                var snapshot = await _trading.GetTradingSnapshotAsync(_account);
                _tradingBook.Apply(snapshot, snapshot: true);
            }
            return (result.Success == true, message);
        }
        catch (Exception exception)
        {
            AppLog.Error("Trading", $"cancel {orderId} failed", exception);
            return (false, "撤单失败: " + exception.Message);
        }
    }

    internal async Task<(bool Success, string Message)> CancelAllOrdersCoreAsync()
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.CancelAllOrdersAsync(_account);
            AppLog.Info("Trading", $"cancel-all ok={result.Success} count={result.OrderIds?.Count ?? 0}");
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
            AppLog.Info("Trading", $"reverse {symbol} ok={result.Success}");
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

    /// <summary>
    /// 移仓：先由 node 校验源/目标合约与目标行情，再生成平源/开目标任务。
    /// </summary>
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
            AppLog.Info(
                "Trading",
                $"roll {request.FromSymbol}->{request.ToSymbol} vol={request.Volume} ok={result.Success}");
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
            AppLog.Info("Trading", $"flatten {symbol ?? "<all>"} ok={result.Success} count={result.OrderIds?.Count ?? 0}");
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
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Source is TextBox or NumericUpDown or Button or ComboBox) return;
            ToggleTradePanel();
            e.Handled = true;
            return;
        }
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key == Key.T)
        {
            AppTheme.Toggle();
            e.Handled = true;
            return;
        }
        var tabIndex = e.Key switch
        {
            Key.D1 => 0,
            Key.D2 => 1,
            Key.D3 => 2,
            Key.D4 => 3,
            _ => -1,
        };
        if (tabIndex >= 0 && tabIndex < MainTabs.ItemCount)
        {
            MainTabs.SelectedIndex = tabIndex;
            AppLog.Debug("Tabs", $"switched to tab {tabIndex}");
            e.Handled = true;
        }
    }

    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        AppTheme.Toggle();
        AppLog.Info("Theme", $"theme switched to {(AppTheme.IsLight ? "light" : "dark")}");
    }

    private void OnThemeChanged()
    {
        ThemeButton.Content = AppTheme.IsLight ? "深色" : "浅色";
        Chart.Palette = AppTheme.Chart;
        if (_bars is { Length: > 0 })
        {
            Chart.SetScene(BuildScene(_symbol, _periodLabel, _bars), fit: false);
        }
    }

    // ---- 搜索、自选、周期与快捷键交互 -------------------------------------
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

    private async void OnWatchlistAddClick(object? sender, RoutedEventArgs e)
    {
        var query = await TextPromptWindow.ShowAsync(this, "添加自选合约", "");
        if (string.IsNullOrWhiteSpace(query)) return;
        var resolved = await ResolveSymbolAsync(query.Trim());
        var symbol = resolved?.Instrument.InstrumentId ?? query.Trim().ToUpperInvariant();
        var name = resolved?.Instrument.Name ?? "";
        if (!symbol.Contains('.') && resolved is null)
        {
            StatusText.Text = "未找到合约: " + query;
            return;
        }
        var existing = _watchlist.FirstOrDefault(item => item.Symbol == symbol);
        if (existing is null)
        {
            _watchlist.Add(new WatchItem(symbol, name));
            Watchlist.SelectedItem = _watchlist[^1];
            StatusText.Text = $"已添加自选 {symbol}";
        }
        else
        {
            Watchlist.SelectedItem = existing;
        }
    }

    private void OnWatchlistRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (Watchlist.SelectedItem is not WatchItem item) return;
        _watchlist.Remove(item);
        StatusText.Text = $"已移除自选 {item.Symbol}";
    }

    private void OnWatchlistPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Watchlist).Properties.IsLeftButtonPressed) return;
        var source = e.Source as Control;
        while (source is not null && source.DataContext is not WatchItem)
        {
            source = source.Parent as Control;
        }
        _watchDragItem = source?.DataContext as WatchItem;
        _watchDragStart = e.GetPosition(Watchlist);
        _watchDragging = false;
    }

    private void OnWatchlistPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_watchDragItem is null || !e.GetCurrentPoint(Watchlist).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(Watchlist);
        if (!_watchDragging)
        {
            if (Math.Abs(point.Y - _watchDragStart.Y) < 6) return;
            _watchDragging = true;
            _suppressWatchSelection = true;
        }
        var source = Watchlist.InputHitTest(point) as Control;
        while (source is not null && source.DataContext is not WatchItem)
        {
            source = source.Parent as Control;
        }
        if (source?.DataContext is not WatchItem target || ReferenceEquals(target, _watchDragItem)) return;
        var from = _watchlist.IndexOf(_watchDragItem);
        var to = _watchlist.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;
        _watchlist.Move(from, to);
        e.Handled = true;
        AppLog.Info("Watchlist", $"moved {_watchDragItem.Symbol} to index {to}");
    }

    private void OnWatchlistPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_watchDragging) _suppressWatchSelection = false;
        _watchDragItem = null;
        _watchDragging = false;
    }

    private void OnWatchlistSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressWatchSelection) return;
        if (Watchlist.SelectedItem is not WatchItem item || item.Symbol == _symbol) return;
        _ = OpenSymbolAsync(item.Symbol, item.Name);
    }

    /// <summary>
    /// 自选列表滚轮切合约：通过 Tunnel 处理，避免被 ListBox 内部
    /// ScrollViewer 先消费；随后由 SelectionChanged 统一触发图表加载。
    /// </summary>
    private void OnWatchlistWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_watchlist.Count < 2 || e.Delta.Y == 0) return;
        var current = Watchlist.SelectedIndex;
        if (current < 0)
        {
            current = _watchlist
                .Select((item, index) => (item, index))
                .FirstOrDefault(pair => pair.item.Symbol == _symbol)
                .index;
        }
        var step = e.Delta.Y < 0 ? 1 : -1;
        var next = (current + step + _watchlist.Count) % _watchlist.Count;
        e.Handled = true;
        if (next == current || _watchlist[next].Symbol == _symbol) return;
        AppLog.Debug("Watchlist", $"wheel select {_watchlist[next].Symbol}");
        Watchlist.SelectedIndex = next;
    }

    /// <summary>
    /// 周期条：所有周期平铺为按钮，不放入二级 ComboBox。
    /// 周期定义集中在 Periods 数组，新增周期只需改这一处。
    /// </summary>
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

    // ---- 格式化/工具 ------------------------------------------------------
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
}
