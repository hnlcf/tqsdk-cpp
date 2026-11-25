using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Dock.Model.Avalonia.Json;
using Dock.Model.Core;
using TqSdk.Chart.Core;

namespace TqSdk.Desktop;

public partial class WorkspaceWindow : Window
{
    private readonly WorkspaceContext _context;
    private readonly WorkspacePageStore _store = new();
    private readonly AvaloniaDockSerializer _serializer = new();
    private readonly DispatcherTimer _refreshTimer;
    private List<WorkspacePageInfo> _pages = [];
    private WorkspaceDockFactory? _factory;
    private WorkspacePageInfo? _currentPage;
    private bool _busy;
    private bool _pageSwitch;

    public WorkspaceWindow()
        : this(CreateDesignContext())
    {
    }

    internal WorkspaceWindow(WorkspaceContext context)
    {
        _context = context;
        InitializeComponent();
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _refreshTimer.Tick += (_, _) => RefreshAll();
        _refreshTimer.Stop();
        Opened += async (_, _) => await LoadAsync();
        Closed += async (_, _) =>
        {
            _refreshTimer.Stop();
            await SaveCurrentAsync();
        };
    }

    private static WorkspaceContext CreateDesignContext() => new()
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
            PageBox.ItemsSource = _pages.Select(page => page.Name).ToList();
            PageBox.SelectedIndex = Math.Max(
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
            }
            catch (Exception exception)
            {
                StatusText.Text = "布局损坏，已恢复默认: " + exception.Message;
            }
        }

        _factory = new WorkspaceDockFactory(_context);
        Dock.InitializeFactory = false;
        Dock.InitializeLayout = false;
        Dock.Factory = _factory;
        layout ??= _factory.CreateLayout();
        Dock.Layout = layout;
        _factory.InitLayout(layout);
        _factory.RefreshCharts();
        StatusText.Text = $"页面：{page.Name}";
    }

    private async Task SaveCurrentAsync()
    {
        if (_currentPage is null || Dock.Layout is null) return;
        try
        {
            var json = _serializer.Serialize(Dock.Layout);
            await _store.SaveLayoutAsync(_currentPage.Id, json);
            StatusText.Text = $"已保存：{_currentPage.Name}";
        }
        catch (Exception exception)
        {
            StatusText.Text = "保存失败: " + exception.Message;
        }
    }

    private async void OnPageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_busy || _pageSwitch) return;
        var index = PageBox.SelectedIndex;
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
        var name = await TextPromptWindow.ShowAsync(this, "重命名页面", _currentPage.Name);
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
    }

    private async void OnFlattenClick(object? sender, RoutedEventArgs e)
    {
        var result = await _context.FlattenPositions(_context.SymbolProvider());
        StatusText.Text = result.Message;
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
        _factory?.AddWidget(kind);
        StatusText.Text = $"已添加组件：{kind}";
    }
}
