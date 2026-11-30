using System.Collections.ObjectModel;
using System.Text.Json.Serialization.Metadata;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TqSdk.Cache;
using TqSdk.Catalog;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.Layout;
using TqSdk.MarketData;
using TqSdk.MarketData.Client;
using TqSdk.Table;
using TqSdk.Trading.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 主窗口：组合 node REST/WS、合约目录、图表、下单与自定义工作区。
/// 启动/数据流/关键方法索引见 board/docs/NATIVE_CODE_MAP.md。
///
/// 后续拆分方向（避免继续膨胀）：
/// - ChartViewController：周期/Pane 配置/BuildScene；
/// - TradingController：交易写操作与 snapshot 收敛；
/// - 自定义页面：顶层 TabItem + WorkspaceView，页面索引持久化。
/// </summary>
public partial class MainWindow : Window
{
    private readonly TerminalViewModel _viewModel = new();
    private readonly TradingBook _tradingBook = new();
    private ObservableCollection<WatchItem> _watchlist = [];
    private readonly WatchlistManager _watchlistManager;
    private WatchlistView _mainWatchlist = null!;
    private readonly ObservableCollection<GlobalSearchEntry> _searchResults = [];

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
    private readonly QuoteBook _quoteBook = new();
    private AccountsResponseDto? _accounts;
    private bool _updatingAccountPicker;
    private bool _switchingAccount;
    private string _source = "initializing";
    private double? _lastAppliedPrice;
    private readonly HashSet<string> _liveQuoteLogged = new(StringComparer.Ordinal);
    private int _streamStatusCode = (int)MarketStreamStatus.Offline;
    private DateTime _nextTradingStatusPollUtc;
    private bool _tradingStatusPolling;
    private TradingStatusDto? _tradingStatus;
    private HolidayStatusDto? _holidayStatus;
    private string _streamSubscriptionSignature = "";
    private readonly bool _frameLogEnabled;
    private readonly MainTradePanelFactory _tradePanelFactory;
    private readonly PanelLayoutView _tradePanelLayout;
    private readonly PageLayout _tradePage;
    private readonly PanelLayoutView _mainPageLayout;
    private readonly PageLayout _mainPage;
    private WorkspaceComponentFactory? _tradeBlotterComponents;
    private readonly string _tradeLayoutPath = NativeDataPath("TQSDK_TRADE_RIGHT_LAYOUT", "trade-layout.json");
    private readonly string _mainLayoutPath = NativeDataPath("TQSDK_TRADE_PAGE_LAYOUT", "trade-page-layout.json");
    private bool _tradePanelCollapsed;
    private readonly Queue<double> _frameSamples = new();
    private readonly System.Diagnostics.Stopwatch _frameClock = new();
    private TimeSpan? _lastFrameTimestamp;
    private bool _updatingSearch;
    private bool _searchAddsToWatchlist;
    private bool _loaded;
    private readonly WorkspacePageStore _workspaceStore = new();
    private readonly WindowPlacementStore _windowPlacementStore = new();
    private readonly DispatcherTimer _windowPlacementTimer;
    private WindowPlacement? _restoredPlacement;
    private bool _windowPlacementReady;
    private PixelPoint _normalWindowPosition;
    private double _normalWindowWidth = TqSdk.Ui.UiTokens.Sizes.WindowWidth;
    private double _normalWindowHeight = TqSdk.Ui.UiTokens.Sizes.WindowHeight;
    private readonly Dictionary<string, TabItem> _workspaceTabs = new(StringComparer.Ordinal);
    private bool _workspaceTabsLoaded;
    private bool _resizeSuspended;
    private string _pendingSearchText = "";
    private int _searchGeneration;
    private int _loadGeneration;
    private TabItem? _tabDragCandidate;
    private Point _tabDragStart;
    private bool _tabDragging;

    private void RestoreWindowPlacement()
    {
        var placement = _windowPlacementStore.Load();
        if (placement is null) return;
        _restoredPlacement = placement;
        if (placement.Width >= MinWidth) Width = placement.Width;
        if (placement.Height >= MinHeight) Height = placement.Height;
        _normalWindowWidth = Width;
        _normalWindowHeight = Height;
        if (placement.X is not null && placement.Y is not null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(placement.X.Value, placement.Y.Value);
        }
        _windowPlacementReady = false;
        AppLog.Info("Window", $"placement loaded {placement.X},{placement.Y} {placement.Width:F0}x{placement.Height:F0} {placement.State}");
    }

    private void ApplyRestoredWindowPlacement()
    {
        var placement = _restoredPlacement;
        if (placement is null) return;
        _windowPlacementReady = false;
        if (Enum.TryParse<WindowState>(placement.State, ignoreCase: true, out var state)
            && state == WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }
        if (placement.Width >= MinWidth) Width = placement.Width;
        if (placement.Height >= MinHeight) Height = placement.Height;
        if (placement.X is not null && placement.Y is not null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(placement.X.Value, placement.Y.Value);
        }
        if (Enum.TryParse<WindowState>(placement.State, ignoreCase: true, out var targetState)
            && targetState != WindowState.Normal)
        {
            WindowState = targetState;
        }
        if (WindowState == WindowState.Normal)
        {
            CaptureNormalWindowGeometry();
        }
        AppLog.Info("Window", $"placement applied {Position} {Width:F0}x{Height:F0} {WindowState}");
    }

    /// <summary>显示器拔插/分辨率变化后，保证窗口仍有足够区域落在某个工作区内。</summary>
    private void ClampWindowToScreens()
    {
        if (Screens.All.Count == 0) return;
        var scaling = RenderScaling > 0 ? RenderScaling : 1;
        var areas = Screens.All.Select(screen => screen.WorkingArea).ToArray();
        var primary = Screens.Primary?.WorkingArea;
        var current = Position;
        var clamped = ScreenPlacementMath.Clamp(
            current, Width, Height, scaling, areas, primary);
        if (clamped == current) return;
        Position = clamped;
        AppLog.Info("Window", $"placement clamped {current} -> {Position} scaling={scaling:0.##}");
    }

    private void ScheduleWindowPlacementSave()
    {
        if (!_windowPlacementReady) return;
        CaptureNormalWindowGeometry();
        _windowPlacementTimer.Stop();
        _windowPlacementTimer.Start();
    }

    private void CaptureNormalWindowGeometry()
    {
        if (WindowState != WindowState.Normal) return;
        if (Width < MinWidth || Height < MinHeight) return;
        _normalWindowPosition = Position;
        _normalWindowWidth = Width;
        _normalWindowHeight = Height;
    }

    private void SaveWindowPlacement(bool capture = true)
    {
        if (!_windowPlacementReady) return;
        if (capture) CaptureNormalWindowGeometry();
        var state = WindowState;
        var placement = new WindowPlacement
        {
            X = _normalWindowPosition.X,
            Y = _normalWindowPosition.Y,
            Width = _normalWindowWidth,
            Height = _normalWindowHeight,
            State = state.ToString(),
        };
        AppLog.Info(
            "Window",
            $"placement save {placement.X},{placement.Y} {placement.Width:F0}x{placement.Height:F0} {placement.State}");
        _windowPlacementStore.Save(placement);
    }

    private static string NativeDataPath(string environmentVariable, string fileName) =>
        Environment.GetEnvironmentVariable(environmentVariable)
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "board",
            fileName);

    private static void WriteSelftest(string name, object payload)
    {
        var path = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_OUTPUT")
                   ?? Path.Combine(Path.GetTempPath(), $"tqsdk-selftest-{name}.json");
        try
        {
            File.WriteAllText(
                path,
                System.Text.Json.JsonSerializer.Serialize(
                    payload,
                    new System.Text.Json.JsonSerializerOptions
                    {
                        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
                        WriteIndented = true,
                        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    }));
            AppLog.Info("Selftest", $"{name} -> {path}");
        }
        catch (Exception exception)
        {
            AppLog.Error("Selftest", $"{name} write failed", exception);
        }
    }

    private async Task RunTabDragSelftestAsync()
    {
        try
        {
            if (CustomWorkspaceTabs().Count < 2)
            {
                var page = await _workspaceStore.CreatePageAsync("拖拽测试");
                AddWorkspaceTab(page, select: false);
            }
            var tabs = CustomWorkspaceTabs();
            var before = tabs.Select(tab => (string)tab.Tag!).ToArray();
            await ReorderWorkspaceTabAsync(tabs[0], MainTabs.Items.Count);
            var after = CustomWorkspaceTabs().Select(tab => (string)tab.Tag!).ToArray();
            var storeOrder = _workspaceStore.Pages.Select(page => page.Id).ToArray();
            WriteSelftest("tab-drag", new
            {
                ok = before.Length >= 2
                     && !before.SequenceEqual(after)
                     && after.SequenceEqual(storeOrder),
                before,
                after,
                storeOrder,
                staticCount = MainTabs.Items.Count - after.Length,
            });
        }
        catch (Exception exception)
        {
            WriteSelftest("tab-drag", new { ok = false, error = exception.Message });
        }
    }

    private async Task WriteTableExportSelftestAsync<T>(
        string kind,
        TradingTableView<T> table) where T : class
    {
        var attachedCopy = await table.CopyToClipboardAsync();
        var copied = attachedCopy || await table.CopyToClipboardAsync(clipboard: Clipboard);
        var basePath = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_OUTPUT")
                       ?? Path.Combine(Path.GetTempPath(), $"tqsdk-selftest-{kind}.json");
        var csvPath = Path.ChangeExtension(basePath, ".csv");
        var exported = await table.ExportCsvAsync(csvPath);
        WriteSelftest("table-export", new
        {
            ok = table.VisibleRows.Count > 0 && copied && exported,
            table = kind,
            rows = table.VisibleRows.Count,
            attachedCopy,
            copied,
            exported,
            csvPath,
            csvBytes = File.Exists(csvPath) ? new FileInfo(csvPath).Length : 0,
            csv = table.BuildCsv(),
            clipboard = table.BuildClipboardText(),
        });
    }

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnGlobalPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnGlobalSearchKeyDown, RoutingStrategies.Tunnel);
        _windowPlacementTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _windowPlacementTimer.Tick += (_, _) =>
        {
            _windowPlacementTimer.Stop();
            SaveWindowPlacement(capture: false);
        };
        RestoreWindowPlacement();
        PositionChanged += (_, _) => ScheduleWindowPlacementSave();
        ThemeButton.Content = AppTheme.IsLight ? "深色" : "浅色";
        TextElement.SetFontWeight(this, AppTheme.UiFontWeight);
        Chart.Palette = AppTheme.Chart;
        AppTheme.ThemeChanged += OnThemeChanged;
        DataContext = _viewModel;
        _watchlistManager = new WatchlistManager();
        if (!_watchlistManager.HasEntries)
        {
            _watchlistManager.Seed(
            [
                new WatchlistEntry("KQ.i@CFFEX.IF", "沪深"),
                new WatchlistEntry("KQ.i@CZCE.SA", "纯碱"),
                new WatchlistEntry("KQ.i@SHFE.ru", "橡胶"),
                new WatchlistEntry("KQ.i@DCE.m", "豆粕"),
            ]);
        }
        _mainWatchlist = new WatchlistView(
            _watchlistManager,
            ResolveSymbolAsync,
            SearchSymbols,
            (symbol, name) => _ = OpenSymbolAsync(symbol, name),
            LookupQuote,
            showSearch: false);
        _watchlist = _mainWatchlist.ActiveItems;
        WatchlistHost.Content = _mainWatchlist;
        _mainWatchlist.ActiveTabChanged += (_, _) =>
        {
            _watchlist = _mainWatchlist.ActiveItems;
            UpdateStreamSubscription();
        };
        _watchlistManager.Changed += (_, _) => UpdateStreamSubscription();
        SearchBox.ItemsSource = _searchResults;
        SearchBox.KeyDown += OnSearchBoxKeyDown;
        InitializeContractTable();
        _optionTQuote = new OptionTQuoteControl(SelectOptionForChart, TogglePayoffLeg);
        OptionTQuoteHost.Content = _optionTQuote;
        _payoff = new OptionPayoffControl();
        OptionPayoffHost.Content = _payoff;
        OptionChart.Palette = AppTheme.Chart;
        UnderlyingChart.Palette = AppTheme.Chart;
        OptionChartPeriodBox.ItemsSource = OptionChartPeriods.Select(period => period.Label).ToArray();
        OptionChartPeriodBox.SelectedIndex = 0;
        OptionStrikeRangeBox.ItemsSource = OptionStrikeRanges;
        ApplyOptionsPageState();
        UpdatePayoff();
        _tradePanelFactory = new MainTradePanelFactory(CreateWorkspaceContext());
        _tradeBlotterComponents = new WorkspaceComponentFactory(CreateWorkspaceContext());
        TradeBlotterHost.Content = _tradeBlotterComponents.CreateBlotterContent();
        _tradePage = LoadTradeRightLayout();
        _tradePanelLayout = new PanelLayoutView(
            _tradePage,
            _tradePanelFactory,
            () => new PanelLayoutNode { Component = "quote", Title = "行情信息" },
            new PanelLayoutTheme
            {
                Separator = AppTheme.PanelSeparator,
                Background = AppTheme.Panel,
                FloatingHeader = AppTheme.Header,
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
                Background = AppTheme.Panel,
                FloatingHeader = AppTheme.Header,
                Border = AppTheme.Border,
                Text = AppTheme.Text,
                Button = AppTheme.Button,
            });
        _mainPageLayout.LayoutChanged += (_, _) => SaveMainPageLayout();
        _tradePanelCollapsed = _mainPageLayout.IsCollapsed("trade-bottom");
        TradePageLayoutHost.Content = _mainPageLayout;
        SaveMainPageLayout();
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_ACCOUNT_SWITCH") is { Length: > 0 } targetAccounts)
        {
            var targets = targetAccounts
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            DispatcherTimer.RunOnce(async () =>
            {
                try
                {
                    foreach (var target in targets) await SwitchAccountAsync(target);
                    var expected = targets.LastOrDefault();
                    WriteSelftest("account-switch", new
                    {
                        ok = expected is not null
                             && string.Equals(_account, expected, StringComparison.Ordinal)
                             && string.Equals(AccountPicker.SelectedItem as string, expected,
                                 StringComparison.Ordinal),
                        account = _account,
                        accounts = (AccountPicker.ItemsSource as IEnumerable<string>)?.ToArray() ?? [],
                        balance = CurrentAccount?.Balance,
                        pickerVisible = AccountPicker.IsVisible,
                    });
                }
                catch (Exception exception)
                {
                    WriteSelftest("account-switch", new
                    {
                        ok = false,
                        error = exception.Message,
                        account = _account,
                        balance = CurrentAccount?.Balance,
                    });
                }
            }, TimeSpan.FromSeconds(4));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_TABLE_EXPORT") is { Length: > 0 } exportTable)
        {
            DispatcherTimer.RunOnce(async () =>
            {
                try
                {
                    switch (exportTable)
                    {
                        case "orders" when _tradeBlotterComponents?.FirstOrderTable is { } orders:
                            await WriteTableExportSelftestAsync("orders", orders);
                            break;
                        case "trades" when _tradeBlotterComponents?.FirstTradeTable is { } trades:
                            await WriteTableExportSelftestAsync("trades", trades);
                            break;
                        case "positions" when _tradeBlotterComponents?.FirstPositionTable is { } positions:
                            await WriteTableExportSelftestAsync("positions", positions);
                            break;
                        case "watchlist" when _mainWatchlist.Table is { } watchlist:
                            await WriteTableExportSelftestAsync("watchlist", watchlist);
                            break;
                        default:
                            WriteSelftest("table-export", new
                            {
                                ok = false,
                                error = $"table {exportTable} unavailable",
                            });
                            break;
                    }
                }
                catch (Exception exception)
                {
                    WriteSelftest("table-export", new { ok = false, error = exception.Message });
                }
            }, TimeSpan.FromSeconds(6));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_INDICATOR_SETTINGS") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                _emaOverlay = true;
                _bollOverlay = true;
                _enabledPanes.Add("macd");
                _enabledPanes.Add("atr");
                ApplyIndicatorSettings(
                    new IndicatorSettings
                    {
                        EmaFast = 5,
                        EmaSlow = 30,
                        BollPeriod = 10,
                        BollMultiplier = 2.5,
                        RsiPeriod = 7,
                        MacdFast = 6,
                        MacdSlow = 13,
                        MacdSignal = 5,
                        AtrPeriod = 7,
                    },
                    persist: true);
                var scene = _bars is { Length: > 0 } ? BuildScene(_symbol, _periodLabel, _bars) : null;
                var reloaded = new IndicatorSettingsStore(_indicatorSettingsStore.Path).Load();
                WriteSelftest("indicator-settings", new
                {
                    ok = scene is not null
                         && reloaded == _indicatorSettings
                         && scene.Series.Any(series => series.Id == "ema5")
                         && scene.Series.Any(series => series.Id == "rsi7"),
                    settings = _indicatorSettings,
                    persisted = reloaded,
                    path = _indicatorSettingsStore.Path,
                    series = scene?.Series.Select(series => series.Id).ToArray() ?? [],
                    panes = scene?.Panes.Select(pane => pane.Title).ToArray() ?? [],
                });
            }, TimeSpan.FromSeconds(4));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_OPTIONS_PAGE") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                MainTabs.SelectedIndex = 2;
                if (_callRows.Count > 0 && _putRows.Count > 0)
                {
                    TogglePayoffLeg(_callRows[0], isCall: true, isLong: true, selected: true);
                    TogglePayoffLeg(_putRows[0], isCall: false, isLong: false, selected: true);
                    _payoffLegs[^1].Quantity = 2;
                    RebuildPayoffLegChips();
                    UpdatePayoff();
                }
                DispatcherTimer.RunOnce(() =>
                {
                    var atmCentered = _optionTQuote.IsAtmCentered;
                    var payoffWidth = OptionTopGrid.ColumnDefinitions[2].ActualWidth;
                    var quoteToPayoff = payoffWidth > 1
                        ? OptionTQuoteHost.Bounds.Width / payoffWidth
                        : 0;
                    WriteSelftest("options-page", new
                    {
                        ok = _callRows.Count > 0 && _putRows.Count > 0 && _payoffLegs.Count == 2
                             && _payoffLegs.Sum(leg => leg.Quantity) == 3
                             && _payoffLegs.Any(leg => !leg.IsLong)
                             && OptionPayoffStats.Text?.Contains("3 手", StringComparison.Ordinal) == true
                             && OptionComboBuyButton.IsEnabled
                             && OptionComboBuyButton.Content?.ToString() == "一键建仓"
                             && atmCentered == true,
                        calls = _callRows.Count,
                        puts = _putRows.Count,
                        underlying = _optionUnderlying,
                        spot = _optionSpot,
                        atmRow = _optionTQuote.AtmRowIndex,
                        atmCentered,
                        chartSymbol = _optionChartSymbol,
                        optionTitle = OptionChartTitle.Text,
                        underlyingTitle = UnderlyingChartTitle.Text,
                        payoff = OptionPayoffStats.Text,
                        comboButton = OptionComboBuyButton.Content?.ToString(),
                        scrollOffset = _optionTQuote.ScrollOffsetY,
                        scrollViewport = _optionTQuote.ScrollViewportHeight,
                        scrollExtent = _optionTQuote.ScrollExtentHeight,
                        topGridWidth = OptionTopGrid.Bounds.Width,
                        tQuoteHostWidth = OptionTQuoteHost.Bounds.Width,
                        tQuoteWidth = _optionTQuote.Bounds.Width,
                        payoffWidth,
                        quoteToPayoff,
                        comboButtonEnabled = OptionComboBuyButton.IsEnabled,
                        legs = _payoffLegs
                            .Select(leg => $"{(leg.IsLong ? "买" : "卖")}{(leg.IsCall ? "C" : "P")}@{leg.Row.Strike:0.###}x{leg.Quantity}")
                            .ToArray(),
                    });
                }, TimeSpan.FromMilliseconds(900));
            }, TimeSpan.FromSeconds(8));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_CONTRACT_BROWSER") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                MainTabs.SelectedIndex = 1;
                SelectContractScope(ContractScope.All, null);
                var allRows = _contractRows.ToArray();
                var allCount = allRows.Length;
                var allAreFutures = allRows.All(row =>
                    string.IsNullOrWhiteSpace(row.Instrument.ClassName)
                    || row.Instrument.ClassName is "FUTURE" or "FUTURE_CONT" or "FUTURE_INDEX");
                SelectContractScope(ContractScope.Main, null);
                var mainOk = _contractRows.Count > 0
                             && _contractRows.All(row => row.InstrumentId.StartsWith("KQ.m@", StringComparison.Ordinal));
                SelectContractScope(ContractScope.Index, null);
                var indexOk = _contractRows.Count > 0
                              && _contractRows.All(row => row.InstrumentId.StartsWith("KQ.i@", StringComparison.Ordinal));
                SelectContractScope(ContractScope.Exchange, "DCE");
                var dceProductTabs = ContractProductTabs.Children.Count;
                var dceMonthlyAverage = _contractRows.Count(row =>
                    row.Instrument.Name.StartsWith("月均", StringComparison.Ordinal)
                    || row.Instrument.ProductName.StartsWith("月均", StringComparison.Ordinal));
                SelectContractScope(ContractScope.Exchange, "SHFE");
                var productTabs = ContractProductTabs.Children.Count;
                var product = _contractProduct;
                var exchangeOk = _contractRows.Count > 0
                                 && _contractRows.All(row => row.ExchangeId == "SHFE"
                                                             && row.Instrument.ClassName is "FUTURE"
                                                             && !row.InstrumentId.Contains('-')
                                                             && string.Equals(row.Instrument.Product, product, StringComparison.Ordinal));
                var visibleOptions = allRows.Count(row => row.Instrument.ClassName is "OPTION" or "FUTURE_OPTION");
                var visibleSpreads = allRows.Count(row => row.InstrumentId.Contains('-'));
                var visibleMonthlyAverage = allRows.Count(row =>
                    row.Instrument.Name.StartsWith("月均", StringComparison.Ordinal)
                    || row.Instrument.ProductName.StartsWith("月均", StringComparison.Ordinal));
                WriteSelftest("contract-browser", new
                {
                    ok = allCount > 900 && allAreFutures && mainOk && indexOk
                         && productTabs > 0 && exchangeOk
                         && visibleOptions == 0 && visibleSpreads == 0
                         && visibleMonthlyAverage == 0
                         && dceProductTabs is > 0 and < 26 && dceMonthlyAverage == 0,
                    allCount,
                    mainCount = _contractRows.Count,
                    productTabs,
                    product,
                    exchangeRows = _contractRows.Count,
                    exchange = "SHFE",
                    classes = (_catalog?.All ?? [])
                        .GroupBy(item => item.ClassName, StringComparer.Ordinal)
                        .Select(group => $"{group.Key}:{group.Count()}")
                        .OrderBy(text => text, StringComparer.Ordinal)
                        .ToArray(),
                    visibleClasses = allRows
                        .GroupBy(row => row.Instrument.ClassName, StringComparer.Ordinal)
                        .Select(group => $"{group.Key}:{group.Count()}")
                        .OrderBy(text => text, StringComparer.Ordinal)
                        .ToArray(),
                    visibleOptions,
                    visibleSpreads,
                    visibleMonthlyAverage,
                    dceProductTabs,
                    dceMonthlyAverage,
                    optionsInAll = (_catalog?.All ?? [])
                        .Count(item => item.ClassName is "OPTION" or "FUTURE_OPTION"),
                });
            }, TimeSpan.FromSeconds(9));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_GLOBAL_SEARCH") == "1")
        {
            DispatcherTimer.RunOnce(async () =>
            {
                var before = _mainWatchlist.ActiveItems.Count;
                var switchedWithoutAdd = await SearchFirstAndOpenForTest("SHFE.rb2701", addToWatchlist: false);
                var afterNoAdd = _mainWatchlist.ActiveItems.Count;
                var alreadyPresent = _mainWatchlist.ActiveItems
                    .Any(item => string.Equals(item.Symbol, "DCE.m2701", StringComparison.Ordinal));
                var switchedWithAdd = await SearchFirstAndOpenForTest("DCE.m2701", addToWatchlist: true);
                var afterAdd = _mainWatchlist.ActiveItems.Count;
                var expectedAdd = alreadyPresent ? afterNoAdd : afterNoAdd + 1;
                WriteSelftest("global-search", new
                {
                    ok = switchedWithoutAdd && switchedWithAdd
                         && afterNoAdd == before
                         && afterAdd == expectedAdd
                         && MainTabs.SelectedIndex == 0,
                    symbol = _symbol,
                    before,
                    afterNoAdd,
                    afterAdd,
                    alreadyPresent,
                });
            }, TimeSpan.FromSeconds(10));
        }
        var optionsStateMode = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_OPTIONS_STATE");
        if (optionsStateMode is "save" or "verify")
        {
            DispatcherTimer.RunOnce(() =>
            {
                MainTabs.SelectedIndex = 2;
                if (optionsStateMode == "save")
                {
                    OptionPageGrid.RowDefinitions = new RowDefinitions("34,0.55*,4,0.45*");
                    OptionTopGrid.ColumnDefinitions = new ColumnDefinitions("*,4,430");
                    _optionTopWidthUserResized = true;
                    OptionChartsGrid.ColumnDefinitions = new ColumnDefinitions("0.42*,4,0.58*");
                    OptionChartPeriodBox.SelectedIndex = 2;
                    OptionPayoffRangeBox.Value = 33;
                    OptionPayoffIvBox.Value = 25;
                    OptionPayoffDaysBox.Value = 60;
                    if (_callRows.Count > 0 && _putRows.Count > 0)
                    {
                        TogglePayoffLeg(_callRows[0], isCall: true, isLong: true, selected: true);
                        TogglePayoffLeg(_putRows[0], isCall: false, isLong: false, selected: true);
                        _payoffLegs[^1].Quantity = 2;
                        RebuildPayoffLegChips();
                        UpdatePayoff();
                    }
                }
                DispatcherTimer.RunOnce(() =>
                {
                    if (optionsStateMode == "save") SaveOptionsPageState();
                    var quoteWidth = OptionTopGrid.ColumnDefinitions[2].ActualWidth;
                    var topHeight = OptionPageGrid.RowDefinitions[1].ActualHeight;
                    var bottomHeight = OptionPageGrid.RowDefinitions[3].ActualHeight;
                    var leftWidth = OptionChartsGrid.ColumnDefinitions[0].ActualWidth;
                    var rightWidth = OptionChartsGrid.ColumnDefinitions[2].ActualWidth;
                    var exchange = OptionExchangeBox.SelectedItem as string;
                    var product = OptionProductBox.SelectedItem as string;
                    var underlying = (OptionContractBox.SelectedItem as OptionProductDto)?.UnderlyingSymbol;
                    var persisted = new OptionsPageStateStore(_optionsStore.Path).Load();
                    var legsMatch = persisted.SelectedLegs.Count == _payoffLegs.Count;
                    if (legsMatch)
                    {
                        for (var index = 0; index < _payoffLegs.Count; index++)
                        {
                            var saved = persisted.SelectedLegs[index];
                            var leg = _payoffLegs[index];
                            legsMatch &= string.Equals(
                                             saved.InstrumentId,
                                             leg.Row.InstrumentId,
                                             StringComparison.Ordinal)
                                         && saved.IsLong == leg.IsLong
                                         && saved.Quantity == leg.Quantity;
                        }
                    }
                    var comboOk = _payoffLegs.Count == 2
                                  && _payoffLegs.Sum(leg => leg.Quantity) == 3
                                  && _payoffLegs.Any(leg => !leg.IsLong)
                                  && legsMatch;
                    var ok = optionsStateMode == "save"
                        ? quoteWidth is > 100 and < 700 && topHeight > 10 && bottomHeight > 10
                          && leftWidth > 10 && rightWidth > 10 && comboOk
                        : Math.Abs(quoteWidth - 430) < 2
                          && OptionChartPeriodBox.SelectedIndex == 2
                          && OptionPayoffRangeBox.Value == 33
                          && OptionPayoffIvBox.Value == 25
                          && OptionPayoffDaysBox.Value == 60
                          && exchange == "CFFEX"
                          && product == "CSI.000300"
                          && underlying == "CSI.000300"
                          && comboOk;
                    WriteSelftest("options-state-" + optionsStateMode, new
                    {
                        ok,
                        quoteWidth,
                        topHeight,
                        bottomHeight,
                        leftWidth,
                        rightWidth,
                        period = OptionChartPeriodBox.SelectedIndex,
                        range = OptionPayoffRangeBox.Value,
                        iv = OptionPayoffIvBox.Value,
                        days = OptionPayoffDaysBox.Value,
                        exchange,
                        product,
                        underlying,
                        comboOk,
                        savedLegs = persisted.SelectedLegs
                            .Select(leg => $"{(leg.IsLong ? "买" : "卖")} {leg.InstrumentId} x{leg.Quantity}")
                            .ToArray(),
                        legs = _payoffLegs
                            .Select(leg => $"{(leg.IsLong ? "买" : "卖")} {leg.Row.InstrumentId} x{leg.Quantity}")
                            .ToArray(),
                    });
                }, TimeSpan.FromMilliseconds(800));
            }, TimeSpan.FromSeconds(7));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_OPTION_THEME") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                MainTabs.SelectedIndex = 2;
                AppTheme.SetLight(true);
                Dispatcher.UIThread.Post(() =>
                {
                    var expected = AppTheme.Chart;
                    var payoffBefore = _payoff.ThemeRefreshes;
                    var ok = AppTheme.IsLight
                             && OptionChart.Palette.Background.Equals(expected.Background)
                             && UnderlyingChart.Palette.Background.Equals(expected.Background)
                             && Chart.Palette.Background.Equals(expected.Background)
                             && payoffBefore > 0
                             && string.Equals(ThemeButton.Content as string, "深色", StringComparison.Ordinal);
                    WriteSelftest("option-theme", new
                    {
                        ok,
                        light = AppTheme.IsLight,
                        optionChart = OptionChart.Palette.Background.ToString(),
                        underlyingChart = UnderlyingChart.Palette.Background.ToString(),
                        expected = expected.Background.ToString(),
                        payoffRefreshes = payoffBefore,
                        button = ThemeButton.Content,
                    });
                }, Avalonia.Threading.DispatcherPriority.Background);
            }, TimeSpan.FromSeconds(8));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_ALGO") == "1")
        {
            DispatcherTimer.RunOnce(async () =>
            {
                try
                {
                    if (_trading is null) throw new InvalidOperationException("trading not connected");
                    var request = new AlgoOrderRequestDto
                    {
                        Order = new InsertOrderRequestDto
                        {
                            InstrumentId = _symbol,
                            Direction = "BUY",
                            Offset = "OPEN",
                            PriceType = "LIMIT",
                            Volume = 1,
                        },
                        Algo = "ICEBERG",
                        PriceMode = "PASSIVE",
                        DisplayVolume = 1,
                        Levels = 1,
                        MaxChildren = 10,
                    };
                    var created = await _trading.SubmitAlgoAsync(request, _account);
                    var listed = await ListAlgosAsync();
                    var found = created.TaskId is not null
                                && listed.Algos.Any(algo => algo.TaskId == created.TaskId);
                    var cancelled = created.TaskId is not null
                        ? await CancelAlgoCoreAsync(created.TaskId)
                        : (false, "no task id");
                    var after = await ListAlgosAsync();
                    var removed = created.TaskId is null
                                  || after.Algos.All(algo => algo.TaskId != created.TaskId);
                    WriteSelftest("algo", new
                    {
                        ok = created.Success == true && found && cancelled.Item1 && removed,
                        created = created.Success,
                        taskId = created.TaskId,
                        found,
                        listedCount = listed.Algos.Count,
                        cancel = cancelled.Item1,
                        cancelMessage = cancelled.Item2,
                        removed,
                    });
                }
                catch (Exception exception)
                {
                    WriteSelftest("algo", new { ok = false, error = exception.Message });
                }
            }, TimeSpan.FromSeconds(4));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_PANEL_SPLIT") == "1")
        {
            DispatcherTimer.RunOnce(
                () => _tradePanelLayout.SplitPanel("tape", SplitOrientation.Vertical),
                TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WEIGHT_SET") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                if (_mainPage.Root is not SplitLayoutNode root || root.Children.Count < 2)
                {
                    WriteSelftest("weight-set", new { ok = false, error = "no root split" });
                    return;
                }
                LayoutOperations.SetWeights(_mainPage, root, [0.33, 0.67]);
                _mainPageLayout.Rebuild();
                SaveMainPageLayout();
                WriteSelftest("weight-set", new
                {
                    ok = Math.Abs(root.Children[0].Weight - 0.33) < 0.01,
                    weights = root.Children.Select(child => child.Weight).ToArray(),
                });
            }, TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WEIGHT_CHECK") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                var root = _mainPage.Root as SplitLayoutNode;
                WriteSelftest("weight-check", new
                {
                    ok = root is { Children.Count: >= 2 }
                         && Math.Abs(root.Children[0].Weight - 0.33) < 0.01,
                    weights = root?.Children.Select(child => child.Weight).ToArray(),
                });
            }, TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_TRADE_COLLAPSE") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                ToggleTradePanel();
                WriteSelftest("trade-collapse", new
                {
                    ok = _mainPageLayout.IsCollapsed("trade-bottom"),
                    collapsed = _mainPageLayout.IsCollapsed("trade-bottom"),
                });
            }, TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(() => ToggleTradePanel(), TimeSpan.FromSeconds(4));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_PANEL_CLOSE") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                var before = _mainPage.Panels().Select(panel => panel.Id).ToHashSet(StringComparer.Ordinal);
                var target = _mainPage.Panels().FirstOrDefault(panel => panel.Id == "right")
                             ?? _mainPage.Panels().FirstOrDefault();
                if (target is null)
                {
                    WriteSelftest("panel-close", new { ok = false, error = "no panel" });
                    return;
                }
                _mainPageLayout.SplitPanel(target.Id, SplitOrientation.Horizontal);
                var added = _mainPage.Panels().FirstOrDefault(panel => !before.Contains(panel.Id));
                var afterSplit = _mainPage.Panels().Count();
                if (added is not null) _mainPageLayout.ClosePanel(added.Id);
                var afterClose = _mainPage.Panels().Count();
                WriteSelftest("panel-close", new
                {
                    ok = added is not null
                         && afterClose == before.Count
                         && _mainPageLayout.PanelComponent(added.Id) is null,
                    afterSplit,
                    afterClose,
                    closeId = added?.Id,
                });
            }, TimeSpan.FromSeconds(2));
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
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EMPTY_PANEL") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                var panel = _mainPage.Panels().FirstOrDefault(candidate => candidate.Component == "chart");
                if (panel is null)
                {
                    WriteSelftest("empty-panel", new { ok = false, error = "no chart panel" });
                    return;
                }
                _mainPageLayout.ClearPanel(panel.Id);
                _mainPageLayout.SelectPanel(panel.Id);
                _mainPageLayout.AddComponentToSelected("watchlist", "空位填充");
                WriteSelftest("empty-panel", new
                {
                    ok = true,
                    panelId = panel.Id,
                    component = _mainPageLayout.PanelComponent(panel.Id),
                    selected = _mainPageLayout.SelectedPanelId,
                });
            }, TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_FLOAT_WATCHLIST") == "1")
        {
            DispatcherTimer.RunOnce(
                () => _mainPageLayout.FloatPanel("watchlist"),
                TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_FLOAT_WATCHLIST_DOCK") == "1")
        {
            string? targetPanelId = null;
            DispatcherTimer.RunOnce(() =>
            {
                var chart = _mainPage.Panels().FirstOrDefault(candidate => candidate.Component == "chart");
                if (chart is null) return;
                targetPanelId = chart.Id;
                _mainPageLayout.ClearPanel(chart.Id);
                var floated = _mainPageLayout.FloatPanel("watchlist");
                AppLog.Info("Selftest", $"float watchlist={floated} source={_mainPageLayout.PanelComponent("watchlist")}");
            }, TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(() =>
            {
                if (targetPanelId is not null)
                {
                    var moved = _mainPageLayout.MoveLastFloatingToEmpty(targetPanelId);
                    AppLog.Info("Selftest", $"move floating to {targetPanelId}={moved}");
                }
            }, TimeSpan.FromSeconds(8));
            DispatcherTimer.RunOnce(() =>
            {
                // 模拟用户从原空 slot 再次添加同类型组件：验证预构建控件不会重复挂载。
                _mainPageLayout.SelectPanel("watchlist");
                _mainPageLayout.AddComponentToSelected("watchlist", "恢复自选");
            }, TimeSpan.FromSeconds(9));
            DispatcherTimer.RunOnce(
                () => WriteSelftest("float-watchlist-dock", new
                {
                    ok = targetPanelId is not null
                         && _mainPageLayout.PanelComponent(targetPanelId) == "watchlist"
                         && _mainPageLayout.PanelComponent("watchlist") == "watchlist",
                    panelId = targetPanelId,
                    component = targetPanelId is null
                        ? null
                        : _mainPageLayout.PanelComponent(targetPanelId),
                    source = _mainPageLayout.PanelComponent("watchlist"),
                }),
                TimeSpan.FromSeconds(11));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_FLOAT_DOCK") == "1")
        {
            DispatcherTimer.RunOnce(() => _mainPageLayout.FloatPanel("right"), TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(
                () => _mainPageLayout.MoveLastFloatingToEmpty("right"),
                TimeSpan.FromSeconds(4));
            DispatcherTimer.RunOnce(
                () => WriteSelftest("float-dock", new
                {
                    ok = _mainPageLayout.PanelComponent("right") == "right",
                    component = _mainPageLayout.PanelComponent("right"),
                }),
                TimeSpan.FromSeconds(6));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WATCHLIST_RESTORE") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                var tab = _watchlistManager.Tabs.FirstOrDefault(
                    candidate => candidate.Name == "黑色系");
                if (tab is not null) _mainWatchlist.SelectTabForTest(tab);
                WriteSelftest("watchlist-restore", new
                {
                    ok = tab is not null
                         && _mainWatchlist.Table?.ColumnOrder.FirstOrDefault() == "last",
                    tabs = _watchlistManager.Tabs.Select(item => item.Name).ToArray(),
                    order = _mainWatchlist.Table?.ColumnOrder,
                });
            }, TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_NEW_PAGE") == "1")
        {
            DispatcherTimer.RunOnce(
                async () => await OnNewWorkspaceTabClickAsync(),
                TimeSpan.FromSeconds(5));
            DispatcherTimer.RunOnce(
                () => WriteSelftest("workspace-pages", new
                {
                    ok = _workspaceTabs.Count == 2 && MainTabs.ItemCount == 5,
                    pages = _workspaceStore.Pages.Select(page => page.Name).ToArray(),
                    tabs = _workspaceTabs.Count,
                    items = MainTabs.ItemCount,
                }),
                TimeSpan.FromSeconds(8));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WORKSPACE_TABS") == "1")
        {
            DispatcherTimer.RunOnce(
                () => WriteSelftest("workspace-tabs", new
                {
                    ok = _workspaceTabs.Count == 2 && MainTabs.ItemCount == 5,
                    pages = _workspaceStore.Pages.Select(page => page.Name).ToArray(),
                    tabs = _workspaceTabs.Count,
                    items = MainTabs.ItemCount,
                }),
                TimeSpan.FromSeconds(5));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_INTRADAY_ZOOM") == "1")
        {
            DispatcherTimer.RunOnce(() => SetPeriodIndex(0, load: true), TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(() =>
            {
                if (_bars is { Length: > 0 })
                {
                    Chart.Viewport.FitToEnd(_bars.Length, 1_200, Chart.RightPaddingBars);
                    Chart.InvalidateVisual();
                }
            }, TimeSpan.FromSeconds(5));
            DispatcherTimer.RunOnce(() =>
            {
                if (_bars is not { Length: > 0 })
                {
                    WriteSelftest("intraday-zoom", new { ok = false, error = "no bars" });
                    return;
                }
                var range = Chart.Viewport.VisibleRange(_bars.Length, 0);
                var days = Enumerable.Range(range.Start, Math.Max(0, range.End - range.Start))
                    .Select(index => LocalDate(_bars[index].TimeMs))
                    .Distinct()
                    .Count();
                WriteSelftest("intraday-zoom", new
                {
                    ok = Chart.Scene?.IsIntraday == true && days > 1,
                    visible = Chart.Viewport.VisibleCount,
                    days,
                });
            }, TimeSpan.FromSeconds(7));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_SEARCH_TOKENS") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                string[] queries = ["mazs", "mazl", "jczs", "jczl", "ma2705", "jiachun705"];
                var result = queries.ToDictionary(
                    query => query,
                    query => SearchSymbols(query, 3)
                        .Select(item => item.Instrument.InstrumentId)
                        .ToArray());
                WriteSelftest("search-tokens", new
                {
                    ok = result["mazs"].Contains("KQ.i@CZCE.MA")
                         && result["mazl"].Contains("KQ.m@CZCE.MA")
                         && result["jczs"].Contains("KQ.i@CZCE.MA")
                         && result["jczl"].Contains("KQ.m@CZCE.MA"),
                    results = result,
                });
            }, TimeSpan.FromSeconds(8));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WATCHLIST_FUZZY_UI") == "1")
        {
            DispatcherTimer.RunOnce(() => _mainWatchlist.SetSearchTextForTest("lwg2701"), TimeSpan.FromSeconds(8));
            DispatcherTimer.RunOnce(
                () => WriteSelftest("watchlist-fuzzy-ui", new
                {
                    ok = _mainWatchlist.SuggestionCount > 0,
                    suggestions = _mainWatchlist.SuggestionCount,
                    text = _mainWatchlist.EntryTextForTest,
                }),
                TimeSpan.FromSeconds(10));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WATCHLIST_FUZZY") == "1")
        {
            DispatcherTimer.RunOnce(async () =>
            {
                var matches = SearchSymbols("lwg2701", 5);
                await _mainWatchlist.AddQueryAsync("lwg2701");
                WriteSelftest("watchlist-fuzzy", new
                {
                    ok = matches.Count > 0
                         && _mainWatchlist.ActiveItems.Any(
                             item => item.Symbol == matches[0].Instrument.InstrumentId),
                    matches = matches.Select(result => result.Instrument.InstrumentId).ToArray(),
                    items = _mainWatchlist.ActiveItems.Select(item => item.Symbol).ToArray(),
                });
            }, TimeSpan.FromSeconds(8));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_INTRADAY") == "1")
        {
            DispatcherTimer.RunOnce(() => SetPeriodIndex(0, load: true), TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(
                () => WriteSelftest("intraday", new
                {
                    ok = _periodLabel == "分时" && Chart.Scene?.IsIntraday == true,
                    period = _periodLabel,
                    bars = _bars?.Length ?? 0,
                    initialVisible = Chart.InitialVisibleBars,
                    visible = Chart.Viewport.VisibleCount,
                }),
                TimeSpan.FromSeconds(6));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WATCHLIST") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                _mainWatchlist.AddTab();
                var tab = _mainWatchlist.ActiveTab;
                _watchlistManager.RenameTab(tab, "黑色系");
                _mainWatchlist.AddSymbol("SHFE.rb2701", "螺纹");
                _mainWatchlist.AddSymbol("DCE.i2701", "铁矿");
                _mainWatchlist.Table?.MoveColumnBefore("last", "symbol");
                _watchlistManager.SaveTableLayouts();
                WriteSelftest("watchlist", new
                {
                    ok = tab.Items.Count == 2
                         && _mainWatchlist.Table?.ColumnOrder.FirstOrDefault() == "last",
                    tabs = _watchlistManager.Tabs.Select(item => new
                    {
                        item.Id,
                        item.Name,
                        Symbols = item.Items.Select(row => row.Symbol).ToArray(),
                    }),
                    order = _mainWatchlist.Table?.ColumnOrder,
                });
            }, TimeSpan.FromSeconds(2));
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_WATCHLIST_REORDER") == "1")
        {
            DispatcherTimer.RunOnce(() =>
            {
                _mainWatchlist.AddTab();
                var tab = _mainWatchlist.ActiveTab;
                _mainWatchlist.AddSymbol("SHFE.rb2701", "螺纹");
                _mainWatchlist.AddSymbol("DCE.i2701", "铁矿");
                _mainWatchlist.AddSymbol("CZCE.MA2701", "甲醇");
                var moved = _mainWatchlist.Table?.RequestRowReorder(
                    tab.Items[tab.Items.Count - 1],
                    tab.Items[0],
                    dropAfter: false) == true;
                var expected = new[] { "CZCE.MA2701", "SHFE.rb2701", "DCE.i2701" };
                var persisted = new WatchlistStore()
                    .LoadState()
                    .Tabs
                    .FirstOrDefault(item => item.Id == tab.Id)
                    ?.Items
                    .Select(item => item.Symbol)
                    .ToArray() ?? [];
                WriteSelftest("watchlist-reorder", new
                {
                    ok = moved
                         && _mainWatchlist.Table?.CanReorderRows == true
                         && tab.Items.Select(item => item.Symbol).SequenceEqual(expected)
                         && persisted.SequenceEqual(expected),
                    order = tab.Items.Select(item => item.Symbol).ToArray(),
                    persisted,
                    canReorder = _mainWatchlist.Table?.CanReorderRows,
                });
            }, TimeSpan.FromSeconds(2));
        }
        BuildPeriodStrip();
        LoadIndicatorSettings();
        LoadChartDrawings();
        BuildPaneMenu();
        Chart.PaneResizeRequested += (_, args) => ResizeChartPanes(args.Heights);
        Chart.PeriodStepRequested += (_, direction) => StepPeriod(direction);
        Chart.HistoryRequested += async (_, _) => await LoadOlderBarsAsync();
        Chart.DrawingCreated += (_, args) => AddChartDrawing(args.Drawing);
        TradeBlotterHost.AddHandler(
            PointerPressedEvent,
            OnPositionsPointerPressed,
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
            ScheduleWindowPlacementSave();
        };
        KeyDown += OnWindowKeyDown;
        _frameLogEnabled = Environment.GetEnvironmentVariable("TQSDK_FRAME_LOG") == "1";
        Opened += async (_, _) =>
        {
            ApplyRestoredWindowPlacement();
            Screens.Changed += (_, _) => Dispatcher.UIThread.Post(ClampWindowToScreens);
            DispatcherTimer.RunOnce(ApplyRestoredWindowPlacement, TimeSpan.FromMilliseconds(250));
            DispatcherTimer.RunOnce(ClampWindowToScreens, TimeSpan.FromMilliseconds(500));
            DispatcherTimer.RunOnce(() =>
            {
                _windowPlacementReady = true;
                ClampWindowToScreens();
                CaptureNormalWindowGeometry();
                SaveWindowPlacement(capture: false);
            }, TimeSpan.FromMilliseconds(1_200));
            if (_frameLogEnabled)
            {
                _frameClock.Start();
                RequestAnimationFrame(OnAnimationFrame);
            }
            await LoadAsync();
            await InitializeWorkspaceTabsAsync();
            if (Environment.GetEnvironmentVariable("TQSDK_OPEN_STRATEGY_PAGE") == "1")
            {
                if (_workspaceTabs.Values.FirstOrDefault(
                        tab => string.Equals(tab.Tag as string, "strategy-workbench", StringComparison.Ordinal))
                    is { } strategyTab)
                {
                    MainTabs.SelectedItem = strategyTab;
                }
            }
            if (Environment.GetEnvironmentVariable("TQSDK_OPEN_RUNTIME_STATUS") == "1")
            {
                _ = OpenRuntimeStatusAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_TAB_DRAG") == "1")
            {
                await RunTabDragSelftestAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_INDICATOR_HOST") == "1")
            {
                await RunIndicatorHostSelftestAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_INDICATOR_IMPORT") == "1")
            {
                await RunIndicatorImportSelftestAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_INDICATOR_IMPORT_DLL") == "1")
            {
                await RunIndicatorDllImportSelftestAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY") == "1")
            {
                await RunStrategySelftestAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_PLUGIN_MANAGER") == "1")
            {
                await RunPluginManagerSelftestAsync();
            }
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY_BACKTEST") == "1")
            {
                await RunStrategyBacktestSelftestAsync();
            }
            var backtestEdgeMode = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_BACKTEST_EDGE");
            if (!string.IsNullOrWhiteSpace(backtestEdgeMode))
            {
                await RunStrategyBacktestEdgeSelftestAsync(
                    backtestEdgeMode.Trim().ToLowerInvariant());
            }
            if (!string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("TQSDK_SELFTEST_GLOBAL_SEARCH")))
            {
                await RunGlobalSearchSelftestAsync();
            }
            ScheduleCaptureWindows();
        };
        Closed += async (_, _) =>
        {
            AppTheme.ThemeChanged -= OnThemeChanged;
            _timer.Stop();
            _resizeTimer.Stop();
            _searchTimer.Stop();
            _windowPlacementTimer.Stop();
            SaveWindowPlacement(capture: false);
            SaveMainPageLayout();
            SaveTradeRightLayout();
            foreach (var tab in _workspaceTabs.Values)
            {
                if (tab.Content is WorkspaceView view) await view.SaveNowAsync();
            }
            await StopIndicatorHostAsync();
            if (_strategyState is not null)
            {
                await _strategyState.Controller.DisposeAsync();
            }
            await StopStreamAsync();
            _accountReconnectTimer?.Stop();
            if (_accountWorkspace is not null)
            {
                await _accountWorkspace.DisposeAsync();
            }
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
            InitializeAccountWorkspace();
            await LoadChartAsync(_symbol, _symbolName, fit: true);
            SelectWatchlist(_symbol);
            StartStream();
            try
            {
                var catalog = await catalogTask;
                StatusText.Text =
                    $"catalog {catalog.InstrumentCount:N0} · {catalog.UpdatedAt:HH:mm:ss} · {_source}";
                AppLog.Info("Catalog", $"loaded {catalog.InstrumentCount:N0} instruments, fromApi={catalog.FromApi}");
                RebuildContractScopeTabs();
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
        if (_trading is null || _options is null) return;
        try
        {
            var accounts = await _trading.GetAccountsAsync();
            _account = AccountSelection.Resolve(accounts, _account);
            _options = _options with { Account = _account };
            UpdateAccountPicker(accounts, _account);
            await LoadTradingSnapshotAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = "交易快照不可用: " + exception.Message;
            AppLog.Warn("Trading", "trading snapshot unavailable", exception);
        }
    }

    private async Task LoadTradingSnapshotAsync()
    {
        if (_trading is null) return;
        var snapshot = await _trading.GetTradingSnapshotAsync(_account);
        _tradingBook.Apply(snapshot, snapshot: true);
        AppLog.Info(
            "Trading",
            $"snapshot account={_account ?? "<default>"} positions={snapshot.Positions?.Count ?? 0} "
            + $"orders={snapshot.Orders?.Count ?? 0} trades={snapshot.Trades?.Count ?? 0}");
    }

    private void UpdateAccountPicker(AccountsResponseDto accounts, string? selected)
    {
        _accounts = accounts;
        _strategyState?.Notify();
        var ids = AccountSelection.Ids(accounts);
        _updatingAccountPicker = true;
        try
        {
            AccountPicker.ItemsSource = ids;
            AccountPicker.IsVisible = AccountSelection.ShouldShowPicker(accounts);
            AccountPicker.SelectedItem = selected is null
                ? null
                : ids.FirstOrDefault(id => string.Equals(id, selected, StringComparison.Ordinal));
        }
        finally
        {
            _updatingAccountPicker = false;
        }
    }

    /// <summary>
    /// 交易账户切换：WS 连接按 account 隔离，必须关闭旧连接、清空交易簿、
    /// 拉取新账户快照后再用新账户重建连接；行情 QuoteBook 跨账户复用。
    /// </summary>
    private async Task SwitchAccountAsync(string accountId)
    {
        if (_trading is null || _options is null) return;
        if (string.Equals(accountId, _account, StringComparison.Ordinal)) return;
        if (_switchingAccount) return;

        _switchingAccount = true;
        AccountPicker.IsEnabled = false;
        var previous = _account;
        var streamStopped = false;
        try
        {
            var accounts = await _trading.GetAccountsAsync();
            if (accounts.Accounts.All(account =>
                    !string.Equals(account.AccountId, accountId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"账户 {accountId} 不存在");
            }

            await StopStreamAsync();
            streamStopped = true;
            _account = accountId;
            _options = _options with { Account = accountId };
            UpdateAccountPicker(accounts, accountId);
            _tradingBook.Clear();
            _streamSubscriptionSignature = "";
            RefreshBlotters();
            RefreshAccount();
            try
            {
                await LoadTradingSnapshotAsync();
            }
            catch (Exception exception)
            {
                // WS snapshot 仍会补齐交易数据；REST 失败不阻断账户切换。
                AppLog.Warn("Trading", $"account {accountId} snapshot unavailable", exception);
            }
            StartStream();
            AppLog.Info("Trading", $"account switched {previous ?? "<default>"} -> {accountId}");
        }
        catch (Exception exception)
        {
            AppLog.Error("Trading", $"account switch to {accountId} failed", exception);
            _account = previous;
            _options = _options with { Account = previous };
            if (_accounts is not null) UpdateAccountPicker(_accounts, previous);
            if (streamStopped)
            {
                try
                {
                    _tradingBook.Clear();
                    RefreshBlotters();
                    RefreshAccount();
                    try
                    {
                        await LoadTradingSnapshotAsync();
                    }
                    catch (Exception snapshotException)
                    {
                        AppLog.Warn("Trading", "account restore snapshot unavailable", snapshotException);
                    }
                    StartStream();
                }
                catch (Exception restoreException)
                {
                    AppLog.Error("Trading", "account restore failed", restoreException);
                }
            }
            throw;
        }
        finally
        {
            _switchingAccount = false;
            AccountPicker.IsEnabled = true;
        }
    }

    private async void OnAccountSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingAccountPicker) return;
        if (AccountPicker.SelectedItem is not string accountId) return;
        try
        {
            await SwitchAccountAsync(accountId);
        }
        catch (Exception exception)
        {
            StatusText.Text = "切换账户失败: " + exception.Message;
        }
    }

    private async Task StopStreamAsync()
    {
        var stream = _stream;
        _stream = null;
        _streamStatusCode = (int)MarketStreamStatus.Offline;
        _streamSubscriptionSignature = "";
        if (stream is not null) await stream.DisposeAsync();
    }

    /// <summary>
    /// 拉取/复用 K 线并替换图表场景。generation 用于丢弃用户快速切换后
    /// 已经过期的异步结果；结果同时更新 DataSourceText（实时/缓存/离线）。
    /// </summary>
    private void StartStream()
    {
        if (_options is null) return;
        _streamSubscriptionSignature = "";
        _stream = new MarketStreamClient(_options, _quoteBook);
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
        _watchlistManager.AllSymbols
            .Append(_symbol)
            .Concat(_contractSymbols)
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
        _watchlistManager.UpdateAll(LookupQuote);
        var currentQuote = LookupQuote(_symbol);
        _tradePanelFactory.Update(currentQuote);
        _tradeBlotterComponents?.RefreshCharts();
        RefreshBlotters();
        RefreshAccount();
        UpdateOptionQuotes();
        RefreshContractQuotes();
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
        MaybeRefreshTradingStatus();
        SetText(TradingStatusText, FormatTradingStatus());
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
    internal WatchlistManager Watchlists => _watchlistManager;
    internal WatchlistView MainWatchlist => _mainWatchlist;
    internal QuoteSnapshot? CurrentQuote => LookupQuote(_symbol);
    internal QuoteSnapshot? LookupQuote(string symbol) =>
        _quoteBook.TryGet(symbol, out var quote) ? quote : null;
    internal PositionSnapshotDto? CurrentPosition =>
        _tradingBook.Snapshot().Positions?.TryGetValue(_symbol, out var position) == true
            ? position
            : null;
    internal AccountSnapshotDto? CurrentAccount => _tradingBook.Snapshot().Account;

    // ---- 自定义工作区窗口 -------------------------------------------------
    private void OnAddMainComponentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string component })
        {
            AddMainComponent(component, ComponentTitle(component));
        }
    }

    private static string ComponentTitle(string component) => component switch
    {
        "chart" => "图表",
        "watchlist" => "自选",
        "quote" => "行情信息",
        "tape" => "分笔成交",
        "order-book" => "盘口",
        "order-ticket" => "三键下单",
        "positions" => "持仓",
        "orders" => "委托",
        "trades" => "成交",
        "blotter" => "交易明细",
        _ => component,
    };

    /// <summary>顶部“组件”入口：优先填充选中的空 panel，否则在选中 panel 右侧切分。</summary>
    private void AddMainComponent(string component, string title)
    {
        if (MainTabs.SelectedItem is TabItem { Content: WorkspaceView workspace })
        {
            workspace.AddComponentFromHost(component, title);
            AppLog.Info("Panel", $"workspace component added {component}");
            return;
        }
        _mainPageLayout.AddComponentToSelected(component, title);
        SaveMainPageLayout();
        AppLog.Info("Panel", $"main page component added {component} selected={_mainPageLayout.SelectedPanelId}");
    }

    private PageLayout LoadMainPageLayout()
    {
        try
        {
            if (File.Exists(_mainLayoutPath))
            {
                var restored = PageLayout.FromJson(File.ReadAllText(_mainLayoutPath));
                if (restored?.Root is not null && restored.Id == TqSdk.Ui.UiTokens.Layout.MainTradePageId)
                {
                    AppLog.Info("Panel", "main page layout restored");
                    return restored;
                }
                if (restored?.Root is not null)
                {
                    AppLog.Info("Panel", $"main page layout migrated from {restored.Id} to {TqSdk.Ui.UiTokens.Layout.MainTradePageId}");
                }
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("Panel", "main page layout load failed; using default", exception);
        }
        return InitialLayouts.MainTradePage();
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

        return InitialLayouts.TradeRightPage();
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
            await _workspaceStore.LoadAsync();
            var page = await _workspaceStore.CreatePageAsync($"自定义 {_workspaceStore.Pages.Count}");
            AddWorkspaceTab(page, select: true);
            AppLog.Info("Workspace", $"top-level page created '{page.Name}' id={page.Id}");
        }
        catch (Exception exception)
        {
            StatusText.Text = "新建页面失败: " + exception.Message;
            AppLog.Error("Workspace", "new top-level page failed", exception);
        }
    }

    private async Task InitializeWorkspaceTabsAsync()
    {
        if (_workspaceTabsLoaded) return;
        _workspaceTabsLoaded = true;
        try
        {
            await _workspaceStore.LoadAsync();
            await _workspaceStore.EnsurePageAsync(
                "strategy-workbench",
                "策略",
                InitialLayouts.StrategyPage().ToJson());
            foreach (var page in _workspaceStore.Pages)
            {
                AddWorkspaceTab(page, select: false);
            }
            AppLog.Info("Workspace", $"top-level pages restored count={_workspaceStore.Pages.Count}");
        }
        catch (Exception exception)
        {
            AppLog.Warn("Workspace", "top-level page restore failed", exception);
        }
    }

    private void AddWorkspaceTab(WorkspacePageInfo page, bool select)
    {
        if (_workspaceTabs.TryGetValue(page.Id, out var existing))
        {
            if (select) MainTabs.SelectedItem = existing;
            return;
        }
        var view = new WorkspaceView(
            CreateWorkspaceContext(),
            page.Id,
            showToolbar: false,
            store: _workspaceStore);
        var header = new TextBlock
        {
            Text = page.Name,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var tab = new TabItem
        {
            Header = header,
            Content = view,
            Tag = page.Id,
        };
        var menu = new ContextMenu();
        var moveLeft = new MenuItem { Header = "上移一页" };
        moveLeft.Click += async (_, _) => await MoveWorkspaceTabAsync(tab, page.Id, -1);
        var moveRight = new MenuItem { Header = "下移一页" };
        moveRight.Click += async (_, _) => await MoveWorkspaceTabAsync(tab, page.Id, 1);
        var rename = new MenuItem { Header = "重命名页面" };
        rename.Click += async (_, _) =>
        {
            var name = await TextPromptWindow.ShowAsync(this, "重命名页面", header.Text ?? page.Name);
            if (string.IsNullOrWhiteSpace(name)) return;
            await _workspaceStore.RenamePageAsync(page.Id, name.Trim());
            header.Text = name.Trim();
        };
        var delete = new MenuItem { Header = "删除页面" };
        delete.Click += async (_, _) => await DeleteWorkspaceTabAsync(tab, page.Id);
        menu.Items.Add(moveLeft);
        menu.Items.Add(moveRight);
        menu.Items.Add(new Separator());
        menu.Items.Add(rename);
        menu.Items.Add(new Separator());
        menu.Items.Add(delete);
        tab.ContextMenu = menu;
        tab.AddHandler(PointerPressedEvent, OnWorkspaceTabPointerPressed, RoutingStrategies.Tunnel);
        tab.AddHandler(PointerMovedEvent, OnWorkspaceTabPointerMoved, RoutingStrategies.Tunnel);
        tab.AddHandler(PointerReleasedEvent, OnWorkspaceTabPointerReleased, RoutingStrategies.Tunnel);
        MainTabs.Items.Add(tab);
        _workspaceTabs[page.Id] = tab;
        if (select) MainTabs.SelectedItem = tab;
    }

    private List<TabItem> CustomWorkspaceTabs() =>
        MainTabs.Items.OfType<TabItem>().Where(tab => tab.Tag is string).ToList();

    private Rect? WorkspaceTabHeaderRect(TabItem tab)
    {
        if (tab.Header is not Control header || header.Bounds.Width <= 0) return null;
        var origin = header.TranslatePoint(new Point(0, 0), MainTabs);
        return origin is null ? null : new Rect(origin.Value, header.Bounds.Size);
    }

    private void OnWorkspaceTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TabItem tab) return;
        if (!e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed) return;
        _tabDragCandidate = tab;
        _tabDragStart = e.GetPosition(MainTabs);
        _tabDragging = false;
        // 立即捕获，保证指针移出标签头后仍能收到 Move/Release 以完成重排。
        e.Pointer.Capture(tab);
        if (Environment.GetEnvironmentVariable("TQSDK_TAB_DEBUG") == "1")
            AppLog.Info("Workspace", $"tab drag press id={tab.Tag} at={_tabDragStart}");
    }

    private void OnWorkspaceTabPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_tabDragCandidate is null || sender is not TabItem tab) return;
        if (!e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(MainTabs);
        if (!_tabDragging)
        {
            var dx = point.X - _tabDragStart.X;
            var dy = point.Y - _tabDragStart.Y;
            if (Math.Abs(dx) + Math.Abs(dy) < 10) return;
            _tabDragging = true;
            tab.Opacity = 0.55;
            e.Pointer.Capture(tab);
            if (Environment.GetEnvironmentVariable("TQSDK_TAB_DEBUG") == "1")
                AppLog.Info("Workspace", $"tab drag start id={tab.Tag} at={point}");
        }
        e.Handled = true;
    }

    private async void OnWorkspaceTabPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var tab = _tabDragCandidate;
        var dragging = _tabDragging;
        _tabDragCandidate = null;
        _tabDragging = false;
        if (tab is null) return;
        tab.Opacity = 1;
        e.Pointer.Capture(null);
        if (!dragging) return;
        var point = e.GetPosition(MainTabs);
        var current = MainTabs.Items.IndexOf(tab);
        var insertIndex = WorkspaceTabInsertIndexAt(point, current);
        if (Environment.GetEnvironmentVariable("TQSDK_TAB_DEBUG") == "1")
            AppLog.Info("Workspace", $"tab drag release id={tab.Tag} at={point} insert={insertIndex}");
        if (insertIndex is not null) await ReorderWorkspaceTabAsync(tab, insertIndex.Value);
    }

    private int? WorkspaceTabInsertIndexAt(Point point, int current)
    {
        var rects = new List<(TabItem Tab, Rect Rect)>();
        foreach (var tab in CustomWorkspaceTabs())
        {
            if (WorkspaceTabHeaderRect(tab) is { } rect) rects.Add((tab, rect));
        }
        if (rects.Count == 0) return null;

        // 拖到某个标签头上时整块视为目标：向右拖放到目标之后，向左拖放到目标之前。
        foreach (var (tab, rect) in rects)
        {
            if (!rect.Contains(point)) continue;
            var target = MainTabs.Items.IndexOf(tab);
            if (target == current) break;
            return current < target ? target + 1 : target;
        }

        var top = rects.Min(item => item.Rect.Top);
        var bottom = rects.Max(item => item.Rect.Bottom);
        if (point.Y < top - 2 || point.Y > bottom + 2) return null;
        var nearest = rects
            .OrderBy(item => Math.Abs(point.X - item.Rect.Center.X))
            .First();
        var index = MainTabs.Items.IndexOf(nearest.Tab);
        return point.X > nearest.Rect.Center.X ? index + 1 : index;
    }

    /// <summary>
    /// 把自定义标签移动到 insertIndex 之前；静态标签（交易/合约列表/期权）不参与重排。
    /// 移动后按 UI 顺序的 delta 同步 WorkspacePageStore 的页面顺序。
    /// </summary>
    private async Task ReorderWorkspaceTabAsync(TabItem tab, int insertIndex)
    {
        if (tab.Tag is not string pageId) return;
        var tabs = CustomWorkspaceTabs();
        if (tabs.Count == 0) return;
        var first = MainTabs.Items.IndexOf(tabs[0]);
        var last = MainTabs.Items.IndexOf(tabs[^1]);
        var current = MainTabs.Items.IndexOf(tab);
        var target = WorkspaceTabReorder.Resolve(current, insertIndex, first, last);
        if (target is null) return;
        var debug = Environment.GetEnvironmentVariable("TQSDK_TAB_DEBUG") == "1";
        if (debug)
            AppLog.Info("Workspace", $"tab reorder storeBefore={string.Join(',', _workspaceStore.Pages.Select(page => page.Id))} current={current} target={target}");
        MainTabs.Items.Remove(tab);
        MainTabs.Items.Insert(target.Value, tab);
        await _workspaceStore.MovePageAsync(pageId, target.Value - current);
        if (debug)
            AppLog.Info("Workspace", $"tab reorder storeAfter={string.Join(',', _workspaceStore.Pages.Select(page => page.Id))}");
        AppLog.Info("Workspace", $"top-level page drag moved id={pageId} delta={target.Value - current}");
    }

    private async Task MoveWorkspaceTabAsync(TabItem tab, string pageId, int delta)
    {
        var current = MainTabs.Items.IndexOf(tab);
        if (current < 0) return;
        var firstCustom = _workspaceTabs.Values
            .Select(candidate => MainTabs.Items.IndexOf(candidate))
            .Where(index => index >= 0)
            .DefaultIfEmpty(3)
            .Min();
        var target = Math.Clamp(current + delta, firstCustom, MainTabs.Items.Count - 1);
        if (target == current) return;
        MainTabs.Items.Remove(tab);
        MainTabs.Items.Insert(target, tab);
        await _workspaceStore.MovePageAsync(pageId, delta);
        AppLog.Info("Workspace", $"top-level page moved id={pageId} delta={delta}");
    }

    private async Task DeleteWorkspaceTabAsync(TabItem tab, string pageId)
    {
        if (_workspaceStore.Pages.Count <= 1)
        {
            StatusText.Text = "至少保留一个自定义页面";
            return;
        }
        if (tab.Content is WorkspaceView view) await view.PrepareForDeleteAsync();
        MainTabs.Items.Remove(tab);
        _workspaceTabs.Remove(pageId);
        await _workspaceStore.DeletePageAsync(pageId);
        if (MainTabs.SelectedIndex < 0) MainTabs.SelectedIndex = 0;
        AppLog.Info("Workspace", $"top-level page deleted id={pageId}");
    }

    private void OpenWorkspace()
    {
        if (_workspaceTabs.Count == 0)
        {
            _ = OnNewWorkspaceTabClickAsync();
            return;
        }
        MainTabs.SelectedItem = _workspaceTabs.Values.First();
        AppLog.Info("Workspace", "workspace tab selected");
    }

    private async Task OnNewWorkspaceTabClickAsync()
    {
        try
        {
            await _workspaceStore.LoadAsync();
            var page = await _workspaceStore.CreatePageAsync($"自定义 {_workspaceStore.Pages.Count}");
            AddWorkspaceTab(page, select: true);
        }
        catch (Exception exception)
        {
            AppLog.Error("Workspace", "new top-level page failed", exception);
        }
    }

    /// <summary>
    /// 工作区组件需要的只读/交易回调集合；主窗口标签和独立窗口共用。
    /// </summary>
    internal WorkspaceContext CreateWorkspaceContext() => new()
    {
        ViewModel = _viewModel,
        Watchlist = _watchlistManager.Tabs[0].Items,
        Watchlists = _watchlistManager,
        SceneProvider = CreateChartSceneSnapshot,
        SymbolProvider = () => _symbol,
        QuoteProvider = () => CurrentQuote,
        QuoteLookup = LookupQuote,
        PositionProvider = () => CurrentPosition,
        AccountProvider = () => CurrentAccount,
        OpenSymbol = (symbol, name) => _ = OpenSymbolAsync(symbol, name),
        ResolveSymbol = ResolveSymbolAsync,
        SearchSymbols = SearchSymbols,
        StepPeriod = StepPeriod,
        ResizeChartPanes = ResizeChartPanes,
        SubmitOrder = SubmitOrderRequestCoreAsync,
        PreflightOrder = PreflightOrderCoreAsync,
        CancelOrder = CancelOrderCoreAsync,
        CancelAllOrders = CancelAllOrdersCoreAsync,
        FlattenPositions = FlattenPositionsCoreAsync,
        ReversePosition = ReversePositionCoreAsync,
        RollPosition = RollPositionCoreAsync,
        ContractsForRoll = ContractsForRoll,
        SubmitAlgo = SubmitAlgoCoreAsync,
        ListAlgos = ListAlgosAsync,
        CancelAlgo = CancelAlgoCoreAsync,
        Strategy = StrategyState,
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
        _mainPageLayout.SetCollapsed("trade-bottom", _tradePanelCollapsed);
        SaveMainPageLayout();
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

    internal async Task<(bool Success, string Message)> SubmitAlgoCoreAsync(AlgoOrderRequestDto request)
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.SubmitAlgoAsync(request, _account);
            var message = result.Success == true
                ? $"算法任务 {result.TaskId} 已创建"
                : result.Error ?? "算法下单失败";
            AppLog.Info(
                "Trading",
                $"algo {request.Algo} {request.Order.InstrumentId} "
                + $"{request.Order.Direction}/{request.Order.Offset} vol={request.Order.Volume} "
                + $"display={request.DisplayVolume} mode={request.PriceMode} "
                + $"ok={result.Success} task={result.TaskId ?? "-"} msg={message}");
            return (result.Success == true, message);
        }
        catch (Exception exception)
        {
            AppLog.Error("Trading", "algo submit failed", exception);
            return (false, "算法下单失败: " + exception.Message);
        }
    }

    internal async Task<AlgoListResponseDto> ListAlgosAsync()
    {
        if (_trading is null) return new AlgoListResponseDto();
        return await _trading.GetAlgosAsync(_account);
    }

    internal async Task<(bool Success, string Message)> CancelAlgoCoreAsync(string taskId)
    {
        if (_trading is null) return (false, "交易未连接");
        try
        {
            var result = await _trading.CancelAlgoAsync(taskId, _account);
            var message = result.Success == true
                ? $"算法任务 {taskId} 已撤销"
                : result.Error ?? "撤销算法任务失败";
            AppLog.Info("Trading", $"algo cancel {taskId} ok={result.Success} msg={message}");
            return (result.Success == true, message);
        }
        catch (Exception exception)
        {
            AppLog.Error("Trading", $"algo cancel {taskId} failed", exception);
            return (false, "撤销算法任务失败: " + exception.Message);
        }
    }

    private IReadOnlyList<InstrumentDto> ContractsForRoll(string symbol)
    {
        if (_catalog is not { IsReady: true }) return [];
        var instrument = _catalog.Find(symbol);
        var product = instrument?.Product;
        if (string.IsNullOrWhiteSpace(product))
        {
            // 连续/指数合约不在 catalog 中时，从交易所.品种 拆产品代码。
            var dot = symbol.LastIndexOf('.');
            var tail = dot >= 0 ? symbol[(dot + 1)..] : symbol;
            product = new string(tail.TakeWhile(char.IsLetter).ToArray()).ToUpperInvariant();
        }
        if (string.IsNullOrWhiteSpace(product)) return [];
        return _catalog.All
            .Where(item => !item.Expired
                           && string.Equals(item.Product, product, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.InstrumentId, StringComparer.Ordinal)
            .ToList();
    }

    private void OnAlgoOrdersClick(object? sender, RoutedEventArgs e)
    {
        if (_trading is null)
        {
            StatusText.Text = "交易未连接";
            return;
        }
        new AlgoOrdersWindow(ListAlgosAsync, CancelAlgoCoreAsync).Show(this);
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
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && MainTabs.SelectedIndex == 0)
        {
            if (e.Source is TextBox or NumericUpDown or Button or ComboBox) return;
            ToggleTradePanel();
            e.Handled = true;
            return;
        }
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key == Key.W)
        {
            var closed = MainTabs.SelectedItem is TabItem { Content: WorkspaceView workspace }
                ? workspace.CloseSelectedPanel()
                : MainTabs.SelectedIndex == 0 && _mainPageLayout.CloseSelectedPanel();
            if (closed) e.Handled = true;
            return;
        }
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
        TextElement.SetFontWeight(this, AppTheme.UiFontWeight);
        Chart.Palette = AppTheme.Chart;
        OptionChart.Palette = AppTheme.Chart;
        UnderlyingChart.Palette = AppTheme.Chart;
        _payoff.RefreshTheme();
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
        IReadOnlyList<InstrumentSearchResult> instruments;
        try
        {
            instruments = await Task.Run(() => _catalog.Search(query, 20));
        }
        catch
        {
            return;
        }
        if (generation != Volatile.Read(ref _searchGeneration)) return;
        _updatingSearch = true;
        _searchResults.Clear();
        foreach (var command in GlobalSearchCatalog.MatchCommands(query)) _searchResults.Add(command);
        foreach (var result in instruments) _searchResults.Add(GlobalSearchEntry.FromInstrument(result));
        _updatingSearch = false;
    }

    private void OnSearchSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingSearch || SearchBox.SelectedItem is not GlobalSearchEntry entry) return;
        CommitSearchEntry(entry);
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var entry = SearchBox.SelectedItem as GlobalSearchEntry
                    ?? _searchResults.FirstOrDefault();
        if (entry is null) return;
        e.Handled = true;
        CommitSearchEntry(entry);
    }

    /// <summary>回车/点选搜索结果：合约切换到图表/下单板，命令直达账户、结算或期权页。</summary>
    private void CommitSearchEntry(GlobalSearchEntry entry)
    {
        _searchTimer.Stop();
        Interlocked.Increment(ref _searchGeneration);
        _updatingSearch = true;
        SearchBox.SelectedItem = null;
        SearchBox.Text = "";
        _searchResults.Clear();
        _updatingSearch = false;
        switch (entry.Route)
        {
            case GlobalSearchRoute.Instrument when entry.Instrument is { } instrument:
                {
                    var addToWatchlist = _searchAddsToWatchlist;
                    _searchAddsToWatchlist = false;
                    MainTabs.SelectedIndex = 0;
                    _ = OpenSymbolAsync(
                        instrument.Instrument.InstrumentId,
                        instrument.Instrument.Name,
                        addToWatchlist: addToWatchlist);
                    break;
                }
            case GlobalSearchRoute.TradePage:
                MainTabs.SelectedIndex = 0;
                break;
            case GlobalSearchRoute.OptionsPage:
                MainTabs.SelectedIndex = 2;
                break;
            case GlobalSearchRoute.AccountManager:
                _ = OpenAccountManagerAsync();
                break;
            case GlobalSearchRoute.AccountSummary:
                _ = OpenAccountSummaryAsync();
                break;
            case GlobalSearchRoute.Settlement:
                _ = OpenSettlementAsync();
                break;
            case GlobalSearchRoute.Transfer:
                _ = OpenTransferAsync();
                break;
        }
    }

    private void OnGlobalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _searchAddsToWatchlist = IsWithin(e.Source as Visual, WatchlistBorder);
    }

    /// <summary>
    /// 任意可打印字符直达全局搜索框；文本/数字输入控件获得焦点时不抢占，
    /// 避免影响下单价格、搜索框和参数输入。
    /// </summary>
    private void OnGlobalSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        var focused = FocusManager?.GetFocusedElement() as Control;
        if (focused is TextBox or AutoCompleteBox or NumericUpDown or ComboBox
            || focused?.FindAncestorOfType<TextBox>() is not null
            || focused?.FindAncestorOfType<AutoCompleteBox>() is not null)
        {
            return;
        }
        var symbol = e.KeySymbol;
        if (string.IsNullOrEmpty(symbol)
            || symbol.Length != 1
            || char.IsControl(symbol[0])
            || char.IsWhiteSpace(symbol[0]))
        {
            return;
        }
        SearchBox.Focus();
        SearchBox.SelectedItem = null;
        SearchBox.Text = symbol;
        var editor = SearchBox.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        if (editor is not null) editor.CaretIndex = editor.Text?.Length ?? 0;
        e.Handled = true;
    }

    private static bool IsWithin(Visual? source, Visual? ancestor)
    {
        if (ancestor is null) return false;
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    /// <summary>
    /// 自检入口：验证全局搜索命令词表命中，并对交易/期权页执行真实路由。
    /// 账户类命令只验证命中，避免自检过程弹出模态窗口。
    /// </summary>
    internal async Task RunGlobalSearchSelftestAsync()
    {
        var query = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_GLOBAL_SEARCH") ?? "";
        var entry = GlobalSearchCatalog.MatchCommands(query).FirstOrDefault();
        var before = MainTabs.SelectedIndex;
        var target = entry?.Route switch
        {
            GlobalSearchRoute.TradePage => 0,
            GlobalSearchRoute.OptionsPage => 2,
            _ => (int?)null,
        };
        if (entry is not null && target is not null) CommitSearchEntry(entry);
        await Task.Delay(250);
        WriteSelftest("global-search", new
        {
            ok = entry is not null
                 && (target is null || MainTabs.SelectedIndex == target)
                 && (target is not null || before == MainTabs.SelectedIndex),
            query,
            route = entry?.Route.ToString(),
            before,
            after = MainTabs.SelectedIndex,
        });
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
        {
            Dispatcher.UIThread.Post(Close);
        }
    }

    /// <summary>自检入口：用第一条搜索结果验证切换合约与“是否加入自选”的行为。</summary>
    internal async Task<bool> SearchFirstAndOpenForTest(string query, bool addToWatchlist)
    {
        var result = SearchSymbols(query, 5).FirstOrDefault();
        if (result is null) return false;
        _searchAddsToWatchlist = addToWatchlist;
        CommitSearchEntry(GlobalSearchEntry.FromInstrument(result));
        await Task.Delay(600);
        return string.Equals(_symbol, result.Instrument.InstrumentId, StringComparison.Ordinal);
    }

    private async void OnWatchlistAddClick(object? sender, RoutedEventArgs e) =>
        await _mainWatchlist.PromptAddAsync();

    private void OnWatchlistRemoveClick(object? sender, RoutedEventArgs e) =>
        _mainWatchlist.RemoveSelected();

    /// <summary>
    /// 周期条：所有周期平铺为按钮，不放入二级 ComboBox。
    /// 周期定义集中在 Periods 数组，新增周期只需改这一处。
    /// </summary>
    /// <summary>自选输入框的模糊搜索入口；catalog 未就绪时返回空列表。</summary>
    internal IReadOnlyList<InstrumentSearchResult> SearchSymbols(string query, int limit = 20)
    {
        if (_catalog is not { IsReady: true } || string.IsNullOrWhiteSpace(query)) return [];
        return _catalog.Search(query, Math.Clamp(limit, 1, 50));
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

    private async Task OpenSymbolAsync(string symbol, string name, bool addToWatchlist = true)
    {
        if (addToWatchlist) AddWatchlist(symbol, name);
        await LoadChartAsync(symbol, name, fit: true);
        SelectWatchlist(symbol);
    }

    private void SelectWatchlist(string symbol) => _mainWatchlist.SelectSymbol(symbol);

    private void AddWatchlist(string symbol, string name) =>
        _mainWatchlist.AddSymbol(symbol, name);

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
