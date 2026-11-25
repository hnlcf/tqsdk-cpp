using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Dock.Model.Avalonia.Json;
using Dock.Model.Core;
using TqSdk.Catalog;
using TqSdk.Chart.Core;
using TqSdk.Table;

namespace TqSdk.Desktop;

public partial class WorkspaceView : UserControl
{
    private readonly WorkspaceContext _context;
    private readonly WorkspacePageStore _store = new();
    private readonly TableLayoutStore _tableLayouts;
    private readonly AvaloniaDockSerializer _serializer = new();
    private readonly DispatcherTimer _refreshTimer;
    private List<WorkspacePageInfo> _pages = [];
    private WorkspaceDockFactory? _factory;
    private WorkspacePageInfo? _currentPage;
    private bool _busy;
    private bool _pageSwitch;
    private bool _loaded;
    private bool _themeHooked;

    private Window? OwnerWindow => TopLevel.GetTopLevel(this) as Window;

    public WorkspaceView()
        : this(CreateDesignContext())
    {
    }

    internal WorkspaceView(WorkspaceContext context)
    {
        _context = context;
        InitializeComponent();
        ThemeButton.Content = AppTheme.IsLight ? "深色" : "浅色";
        _tableLayouts = new TableLayoutStore(Path.Combine(_store.RootPath, "tables.json"));
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _refreshTimer.Tick += (_, _) => RefreshAll();
        _refreshTimer.Stop();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        Loaded += async (_, _) =>
        {
            AppLog.Info("Workspace", "workspace view loaded");
            if (!_themeHooked)
            {
                AppTheme.ThemeChanged += OnThemeChanged;
                _themeHooked = true;
            }
            if (_loaded)
            {
                _refreshTimer.Start();
                return;
            }
            _loaded = true;
            await LoadAsync();
        };
        Unloaded += async (_, _) =>
        {
            AppLog.Info("Workspace", "workspace view unloaded");
            _refreshTimer.Stop();
            if (_themeHooked)
            {
                AppTheme.ThemeChanged -= OnThemeChanged;
                _themeHooked = false;
            }
            await SaveCurrentAsync();
        };
    }

    internal static WorkspaceContext CreateDesignContext() => new()
    {
        ViewModel = new TerminalViewModel(),
        Watchlist = new ObservableCollection<WatchItem>(),
        SceneProvider = () => new ChartScene
        {
            Symbol = "--",
            PeriodLabel = "1m",
            Bars = [],
            Panes = [new ChartPane("main", "主图", ChartPaneKind.Main, 1)],
            Series = [],
        },
        SymbolProvider = () => "--",
        QuoteProvider = () => null,
        QuoteLookup = _ => null,
        PositionProvider = () => null,
        AccountProvider = () => null,
        OpenSymbol = (_, _) => { },
        ResolveSymbol = _ => Task.FromResult<InstrumentSearchResult?>(null),
        StepPeriod = _ => { },
        ResizeChartPanes = _ => { },
        SubmitOrder = _ => Task.FromResult((false, "设计模式")),
        PreflightOrder = _ => Task.FromResult(new TqSdk.Contracts.PreInsertCheckDto
        {
            Ok = false,
            Error = "设计模式",
        }),
        CancelOrder = _ => Task.FromResult((false, "设计模式")),
        CancelAllOrders = () => Task.FromResult((false, "设计模式")),
        FlattenPositions = _ => Task.FromResult((false, "设计模式")),
        ReversePosition = _ => Task.FromResult((false, "设计模式")),
        RollPosition = _ => Task.FromResult((false, "设计模式")),
    };

    private void RefreshAll()
    {
        _factory?.RefreshCharts();
        var account = _context.AccountProvider();
        SetText(WorkspaceBalanceText, WorkspaceText.Money(account?.Balance));
        SetText(WorkspaceAvailableText, WorkspaceText.Money(account?.Available));
        SetText(WorkspaceProfitText, WorkspaceText.Money(account?.FloatProfit));
    }

    private static void SetText(TextBlock block, string value)
    {
        if (block.Text != value) block.Text = value;
    }

    private async Task LoadAsync()
    {
        _busy = true;
        try
        {
            await _store.LoadAsync();
            _pages = _store.Pages.ToList();
            RefreshPageBox(_store.ActivePageId);
            var page = _pages.FirstOrDefault(item => item.Id == _store.ActivePageId) ?? _pages[0];
            await ApplyPageAsync(page, saveCurrent: false);
            _refreshTimer.Start();
        }
        catch (Exception exception)
        {
            StatusText.Text = "布局初始化失败: " + exception.Message;
            AppLog.Error("Workspace", "layout initialization failed", exception);
        }
        finally
        {
            _busy = false;
        }
    }

    private void RefreshPageBox(string activePageId)
    {
        _pageSwitch = true;
        try
        {
            PageTabs.ItemsSource = _pages.Select(page => page.Name).ToList();
            PageTabs.SelectedIndex = Math.Max(
                0,
                _pages.FindIndex(page => page.Id == activePageId));
        }
        finally
        {
            _pageSwitch = false;
        }
    }

    private async Task ApplyPageAsync(WorkspacePageInfo page, bool saveCurrent)
    {
        if (saveCurrent) await SaveCurrentAsync();
        _currentPage = page;
        await _store.SetActivePageAsync(page.Id);
        var layoutJson = await _store.LoadLayoutAsync(page.Id);
        IDock? layout = null;
        if (!string.IsNullOrWhiteSpace(layoutJson))
        {
            try
            {
                layout = _serializer.Deserialize<IDock?>(layoutJson);
                AppLog.Info("Workspace", $"page '{page.Name}' layout restored ({layoutJson.Length} chars)");
            }
            catch (Exception exception)
            {
                StatusText.Text = "布局损坏，已恢复默认: " + exception.Message;
                AppLog.Warn("Workspace", $"page '{page.Name}' layout corrupt, using default", exception);
            }
        }

        _factory = new WorkspaceDockFactory(_context, _tableLayouts);
        Dock.InitializeFactory = false;
        Dock.InitializeLayout = false;
        Dock.Factory = _factory;
        layout ??= _factory.CreateLayout();
        Dock.Layout = layout;
        _factory.InitLayout(layout);
        _factory.RefreshCharts();
        StatusText.Text = $"页面：{page.Name}";
        AppLog.Info("Workspace", $"page '{page.Name}' activated");
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_LAYOUT") is { Length: > 0 } dumpPath)
        {
            var json = _serializer.Serialize(layout);
            await File.WriteAllTextAsync(dumpPath, json);
            StatusText.Text = $"布局自检已写入 {dumpPath}";
        }
    }

    internal Task SaveNowAsync() => SaveCurrentAsync();

    private async Task SaveCurrentAsync()
    {
        if (_currentPage is null || Dock.Layout is null) return;
        try
        {
            var json = _serializer.Serialize(Dock.Layout);
            await _store.SaveLayoutAsync(_currentPage.Id, json);
            StatusText.Text = $"已保存：{_currentPage.Name}";
            AppLog.Info("Workspace", $"page '{_currentPage.Name}' layout saved ({json.Length} chars)");
        }
        catch (Exception exception)
        {
            StatusText.Text = "保存失败: " + exception.Message;
            AppLog.Error("Workspace", "layout save failed", exception);
        }
    }

    private async void OnPageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_busy || _pageSwitch) return;
        var index = PageTabs.SelectedIndex;
        if (index < 0 || index >= _pages.Count) return;
        var page = _pages[index];
        if (page.Id == _currentPage?.Id) return;
        _busy = true;
        try
        {
            await ApplyPageAsync(page, saveCurrent: true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnNewPageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            await SaveCurrentAsync();
            var page = await _store.CreatePageAsync($"页面 {_pages.Count + 1}");
            AppLog.Info("Workspace", $"page created '{page.Name}' id={page.Id}");
            _pages = _store.Pages.ToList();
            RefreshPageBox(page.Id);
            await ApplyPageAsync(page, saveCurrent: false);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnRenamePageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _currentPage is null) return;
        var owner = OwnerWindow;
        if (owner is null) return;
        var name = await TextPromptWindow.ShowAsync(owner, "重命名页面", _currentPage.Name);
        if (string.IsNullOrWhiteSpace(name) || name == _currentPage.Name) return;
        await _store.RenamePageAsync(_currentPage.Id, name);
        _pages = _store.Pages.ToList();
        RefreshPageBox(_currentPage.Id);
        StatusText.Text = $"已重命名：{name}";
    }

    private async void OnDuplicatePageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _currentPage is null) return;
        _busy = true;
        try
        {
            await SaveCurrentAsync();
            var json = Dock.Layout is null ? null : _serializer.Serialize(Dock.Layout);
            var page = await _store.CreatePageAsync($"{_currentPage.Name} 副本", json);
            _pages = _store.Pages.ToList();
            RefreshPageBox(page.Id);
            await ApplyPageAsync(page, saveCurrent: false);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnDeletePageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _currentPage is null || _pages.Count <= 1) return;
        _busy = true;
        try
        {
            await _store.DeletePageAsync(_currentPage.Id);
            _pages = _store.Pages.ToList();
            var page = _pages[0];
            RefreshPageBox(page.Id);
            await ApplyPageAsync(page, saveCurrent: false);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnCancelAllClick(object? sender, RoutedEventArgs e)
    {
        var result = await _context.CancelAllOrders();
        StatusText.Text = result.Message;
        AppLog.Info("Workspace", "cancel all result: " + result.Message);
    }

    private async void OnFlattenClick(object? sender, RoutedEventArgs e)
    {
        var result = await _context.FlattenPositions(_context.SymbolProvider());
        StatusText.Text = result.Message;
        AppLog.Info("Workspace", "flatten result: " + result.Message);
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
        _factory?.ApplyTheme();
        AppLog.Info("Theme", $"workspace theme now {(AppTheme.IsLight ? "light" : "dark")}");
    }

    private async void OnRollClick(object? sender, RoutedEventArgs e)
    {
        var position = _context.PositionProvider();
        var volume = Math.Max(position?.VolumeLong ?? 0, position?.VolumeShort ?? 0);
        if (volume <= 0)
        {
            StatusText.Text = "当前合约没有可移仓持仓";
            return;
        }
        var owner = OwnerWindow;
        if (owner is null) return;
        var request = await RollPositionWindow.ShowAsync(owner, _context.SymbolProvider(), volume);
        if (request is null) return;
        var result = await _context.RollPosition(request);
        StatusText.Text = result.Message;
        AppLog.Info("Workspace", "roll result: " + result.Message);
    }

    private async void OnSaveLayoutClick(object? sender, RoutedEventArgs e) => await SaveCurrentAsync();

    private void OnResetLayoutClick(object? sender, RoutedEventArgs e)
    {
        if (_factory is null) return;
        var layout = _factory.CreateLayout();
        Dock.Layout = layout;
        _factory.InitLayout(layout);
        _factory.RefreshCharts();
        StatusText.Text = "已恢复当前页面默认布局";
    }

    private void OnAddChartClick(object? sender, RoutedEventArgs e) => AddWidget("chart");
    private void OnAddWatchlistClick(object? sender, RoutedEventArgs e) => AddWidget("watchlist");
    private void OnAddTicketClick(object? sender, RoutedEventArgs e) => AddWidget("order-ticket");
    private void OnAddQuoteClick(object? sender, RoutedEventArgs e) => AddWidget("quote");
    private void OnAddBookClick(object? sender, RoutedEventArgs e) => AddWidget("order-book");
    private void OnAddTapeClick(object? sender, RoutedEventArgs e) => AddWidget("tape");
    private void OnAddPositionsClick(object? sender, RoutedEventArgs e) => AddWidget("positions");
    private void OnAddOrdersClick(object? sender, RoutedEventArgs e) => AddWidget("orders");
    private void OnAddTradesClick(object? sender, RoutedEventArgs e) => AddWidget("trades");

    private void AddWidget(string kind)
    {
        StatusText.Text = _factory?.AddWidget(kind) ?? "布局尚未加载";
    }
}
