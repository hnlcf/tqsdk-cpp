using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TqSdk.Catalog;
using TqSdk.Contracts;
using TqSdk.Chart.Core;
using TqSdk.Layout;
using TqSdk.Table;

namespace TqSdk.Desktop;

public partial class WorkspaceView : UserControl
{
    private readonly WorkspaceContext _context;
    private readonly WorkspacePageStore _store;
    private readonly string? _pinnedPageId;
    private readonly bool _showToolbar;
    private readonly TableLayoutStore _tableLayouts;
    private readonly DispatcherTimer _refreshTimer;
    private List<WorkspacePageInfo> _pages = [];
    private WorkspacePageInfo? _currentPage;
    private PageLayout? _pageLayout;
    private PanelLayoutView? _panelView;
    private WorkspaceComponentFactory? _components;
    private bool _busy;
    private bool _pageSwitch;
    private bool _loaded;
    private bool _themeHooked;
    private bool _suppressSave;

    private Window? OwnerWindow => TopLevel.GetTopLevel(this) as Window;

    public WorkspaceView()
        : this(CreateDesignContext())
    {
    }

    internal WorkspaceView(
        WorkspaceContext context,
        string? pinnedPageId = null,
        bool showToolbar = true,
        WorkspacePageStore? store = null)
    {
        _context = context;
        _store = store ?? new WorkspacePageStore();
        _pinnedPageId = pinnedPageId;
        _showToolbar = showToolbar;
        InitializeComponent();
        if (!_showToolbar) WorkspaceToolbar.IsVisible = false;
        ThemeButton.Content = AppTheme.IsLight ? "深色" : "浅色";
        TextElement.SetFontWeight(this, AppTheme.UiFontWeight);
        _tableLayouts = new TableLayoutStore(Path.Combine(_store.RootPath, "tables.json"));
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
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
        Watchlists = new WatchlistManager(new WatchlistStore(Path.Combine(Path.GetTempPath(), "tqsdk-design-watchlist.json"))),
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
        SearchSymbols = (_, _) => [],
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
        ContractsForRoll = _ => [],
        SubmitAlgo = _ => Task.FromResult((false, "设计模式")),
        ListAlgos = () => Task.FromResult(new AlgoListResponseDto()),
        CancelAlgo = _ => Task.FromResult((false, "设计模式")),
        Strategy = new StrategyWorkbenchState(new StrategyController(
            (_, _, _) => Task.FromResult<IReadOnlyList<TqSdk.Strategy.Contracts.StrategyBar>>([]),
            _ => 1.0,
            instrumentSpec: _ => (0.01, 2))),
    };

    internal Task SaveNowAsync() => SaveCurrentAsync();

    /// <summary>顶层页签删除前先保存一次，并禁止随后的 Unloaded 重新写回页面索引。</summary>
    internal async Task PrepareForDeleteAsync()
    {
        if (_suppressSave) return;
        await SaveCurrentAsync();
        _suppressSave = true;
    }

    private void RefreshAll()
    {
        _components?.RefreshCharts();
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
            await _store.EnsureLoadedAsync();
            _pages = _store.Pages.ToList();
            RefreshPageTabs(_store.ActivePageId);
            var page = _pages.FirstOrDefault(item =>
                           item.Id == (_pinnedPageId ?? _store.ActivePageId))
                       ?? _pages[0];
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

    private void RefreshPageTabs(string activePageId)
    {
        _pageSwitch = true;
        try
        {
            PageTabs.ItemsSource = _pages.Select(page => page.Name).ToList();
            PageTabs.SelectedIndex = Math.Max(0, _pages.FindIndex(page => page.Id == activePageId));
            RefreshFloatingMoveTargets();
        }
        finally
        {
            _pageSwitch = false;
        }
    }

    private void BuildPanelView(PageLayout page)
    {
        var components = new WorkspaceComponentFactory(_context, _tableLayouts);
        var factory = new WorkspacePanelComponentFactory(components);
        var view = new PanelLayoutView(
            page,
            factory,
            () => new PanelLayoutNode
            {
                Component = "chart",
                Title = $"图表 {_pages.Count + 1}",
            },
            new PanelLayoutTheme
            {
                Separator = AppTheme.PanelSeparator,
                Background = AppTheme.Panel,
                FloatingHeader = AppTheme.Header,
                Border = AppTheme.Border,
                Text = AppTheme.Text,
                Button = AppTheme.Button,
            });
        view.LayoutChanged += (_, _) => SaveCurrentLayoutLater();
        view.FloatingMoveRequested += (_, request) => _ = MoveFloatingToPageAsync(request);
        view.SetFloatingMoveTargets(FloatingMoveTargets());
        _components = components;
        _panelView = view;
        _pageLayout = page;
        LayoutHost.Content = view;
        components.RefreshCharts();
    }

    private IReadOnlyList<(string Id, string Name)> FloatingMoveTargets() =>
        _pages
            .Where(page => page.Id != _currentPage?.Id)
            .Select(page => (page.Id, page.Name))
            .ToArray();

    private async Task MoveFloatingToPageAsync(FloatingMoveRequestedEventArgs request)
    {
        if (_busy || _currentPage is null || request.TargetPageId == _currentPage.Id) return;
        var target = _pages.FirstOrDefault(page => page.Id == request.TargetPageId);
        if (target is null) return;
        try
        {
            PageLayout targetLayout;
            var json = await _store.LoadLayoutAsync(target.Id);
            try
            {
                targetLayout = string.IsNullOrWhiteSpace(json)
                    ? CreateDefaultPage(target.Id, target.Name)
                    : PageLayout.FromJson(json) ?? CreateDefaultPage(target.Id, target.Name);
            }
            catch
            {
                targetLayout = CreateDefaultPage(target.Id, target.Name);
            }
            targetLayout.Floating.Add(new PanelLayoutNode
            {
                Id = Guid.NewGuid().ToString("N"),
                Component = request.Component,
                Title = request.Title,
            });
            await _store.SaveLayoutAsync(target.Id, targetLayout.ToJson());
            _panelView?.CompleteFloatingMove(request.Token);
            await SaveCurrentAsync();
            StatusText.Text = $"已移动“{request.Title}”到页面：{target.Name}";
            AppLog.Info(
                "Workspace",
                $"floating component '{request.Component}' moved to page '{target.Name}'");
        }
        catch (Exception exception)
        {
            StatusText.Text = "移动组件失败: " + exception.Message;
            AppLog.Error("Workspace", "floating move failed", exception);
        }
    }

    private void RefreshFloatingMoveTargets()
    {
        _panelView?.SetFloatingMoveTargets(FloatingMoveTargets());
    }

    private async Task ApplyPageAsync(WorkspacePageInfo page, bool saveCurrent)
    {
        if (saveCurrent) await SaveCurrentAsync();
        _currentPage = page;
        await _store.SetActivePageAsync(page.Id);
        PageLayout? layout = null;
        var json = await _store.LoadLayoutAsync(page.Id);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                layout = PageLayout.FromJson(json);
                if (layout?.Root is not null)
                {
                    AppLog.Info("Workspace", $"page '{page.Name}' panel layout restored ({json.Length} chars)");
                }
                else
                {
                    layout = null;
                }
            }
            catch (Exception exception)
            {
                StatusText.Text = "布局损坏，已恢复默认: " + exception.Message;
                AppLog.Warn("Workspace", $"page '{page.Name}' layout corrupt, using default", exception);
            }
        }
        BuildPanelView(layout ?? CreateDefaultPage(page.Id, page.Name));
        StatusText.Text = $"页面：{page.Name}";
        AppLog.Info("Workspace", $"page '{page.Name}' activated");
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_LAYOUT") is { Length: > 0 } dumpPath)
        {
            if (_pageLayout is not null)
            {
                await File.WriteAllTextAsync(dumpPath, _pageLayout.ToJson());
                StatusText.Text = $"布局自检已写入 {dumpPath}";
            }
        }
    }

    private void SaveCurrentLayoutLater()
    {
        // LayoutChanged 可能来自一次拖动中的多次事件，轻量 debounce 到下一 tick。
        Dispatcher.UIThread.Post(() => _ = SaveCurrentAsync());
    }

    private async Task SaveCurrentAsync()
    {
        if (_suppressSave || _currentPage is null || _pageLayout is null) return;
        try
        {
            var json = _pageLayout.ToJson();
            await _store.SaveLayoutAsync(_currentPage.Id, json);
            StatusText.Text = $"已保存：{_currentPage.Name}";
            AppLog.Info("Workspace", $"page '{_currentPage.Name}' panel layout saved ({json.Length} chars)");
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
            RefreshPageTabs(page.Id);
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
        RefreshPageTabs(_currentPage.Id);
        StatusText.Text = $"已重命名：{name}";
    }

    private async void OnDuplicatePageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _currentPage is null || _pageLayout is null) return;
        _busy = true;
        try
        {
            await SaveCurrentAsync();
            var page = await _store.CreatePageAsync($"{_currentPage.Name} 副本", _pageLayout.ToJson());
            _pages = _store.Pages.ToList();
            RefreshPageTabs(page.Id);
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
            RefreshPageTabs(page.Id);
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
        TextElement.SetFontWeight(this, AppTheme.UiFontWeight);
        _components?.ApplyTheme();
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
        var symbol = _context.SymbolProvider();
        var request = await RollPositionWindow.ShowAsync(
            owner,
            symbol,
            volume,
            _context.ContractsForRoll(symbol));
        if (request is null) return;
        var result = await _context.RollPosition(request);
        StatusText.Text = result.Message;
        AppLog.Info("Workspace", "roll result: " + result.Message);
    }

    private async void OnSaveLayoutClick(object? sender, RoutedEventArgs e) => await SaveCurrentAsync();

    private void OnResetLayoutClick(object? sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        BuildPanelView(CreateDefaultPage(_currentPage.Id, _currentPage.Name));
        StatusText.Text = "已恢复当前页面默认布局";
        _ = SaveCurrentAsync();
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

    internal bool CloseSelectedPanel() => _panelView?.CloseSelectedPanel() == true;

    /// <summary>顶部“组件”菜单在自定义页激活时调用的入口。</summary>
    internal void AddComponentFromHost(string kind, string title)
    {
        if (_panelView is null) return;
        _panelView.AddComponentToSelected(kind, title);
        _ = SaveCurrentAsync();
    }

    private void AddWidget(string kind)
    {
        if (_panelView is null)
        {
            StatusText.Text = "布局尚未加载";
            return;
        }
        var title = kind switch
        {
            "chart" => "图表",
            "watchlist" => "自选",
            "quote" => "行情信息",
            "tape" => "分笔成交",
            "order-book" => "盘口",
            "order-ticket" => "下单",
            "positions" => "持仓",
            "orders" => "委托",
            "trades" => "成交",
            _ => kind,
        };
        _panelView.AddComponentToSelected(kind, title);
        StatusText.Text = $"已添加 {title}";
        _ = SaveCurrentAsync();
    }

    private static PageLayout CreateDefaultPage(string id, string name)
    {
        static PanelLayoutNode Panel(string id, string component, string title) => new()
        {
            Id = id,
            Component = component,
            Title = title,
        };

        var rightRail = new SplitLayoutNode
        {
            Orientation = SplitOrientation.Vertical,
            Children =
            {
                new LayoutChild { Node = Panel("quote", "quote", "行情信息"), Weight = 0.24 },
                new LayoutChild { Node = Panel("tape", "tape", "分笔成交"), Weight = 0.18 },
                new LayoutChild { Node = Panel("book", "order-book", "盘口"), Weight = 0.31 },
                new LayoutChild { Node = Panel("ticket", "order-ticket", "下单"), Weight = 0.27 },
            },
        };
        var center = new SplitLayoutNode
        {
            Orientation = SplitOrientation.Vertical,
            Children =
            {
                new LayoutChild { Node = Panel("chart", "chart", "图表"), Weight = 0.68 },
                new LayoutChild { Node = Panel("blotter", "blotter", "交易明细"), Weight = 0.32 },
            },
        };
        var root = new SplitLayoutNode
        {
            Orientation = SplitOrientation.Horizontal,
            Children =
            {
                new LayoutChild { Node = Panel("watchlist", "watchlist", "自选"), Weight = 0.18 },
                new LayoutChild { Node = center, Weight = 0.58 },
                new LayoutChild { Node = rightRail, Weight = 0.24 },
            },
        };
        return new PageLayout { Id = id, Name = name, Root = root };
    }
}
