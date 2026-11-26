using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using TqSdk.Table;

namespace TqSdk.Desktop;

internal sealed partial class WorkspaceDockFactory : Factory
{
    private readonly WorkspaceContext _context;
    private readonly TableLayoutStore? _tableLayouts;
    private readonly List<WorkspaceChartWidget> _charts = [];
    private readonly List<WorkspaceQuoteWidget> _quotes = [];
    private readonly List<WorkspaceOrderBookWidget> _books = [];
    private readonly List<WorkspaceTapeWidget> _tapes = [];
    private readonly List<WorkspaceOrderTicketWidget> _tickets = [];
    private readonly List<WorkspaceWatchlistWidget> _watchlists = [];
    private readonly List<TradingTableView<PositionRow>> _positionTables = [];
    private readonly List<TradingTableView<OrderRow>> _orderTables = [];
    private readonly List<TradingTableView<TradeRow>> _tradeTables = [];
    private DocumentDock? _chartDock;
    private DocumentDock? _blotterDock;
    private ToolDock? _leftDock;
    private ToolDock? _rightDock;
    private ToolDock? _quoteDock;
    private ToolDock? _bookDock;
    private ToolDock? _tapeDock;
    private int _nextChart = 1;

    public WorkspaceDockFactory(WorkspaceContext context, TableLayoutStore? tableLayouts = null)
    {
        _context = context;
        _tableLayouts = tableLayouts;
        ApplyTheme();
    }

    public void ApplyTheme()
    {
        foreach (var chart in _charts) chart.ApplyTheme();
    }

    public override IRootDock CreateLayout()
    {
        _nextChart = 1;
        _charts.Clear();
        _quotes.Clear();
        _books.Clear();
        _tapes.Clear();
        _tickets.Clear();
        _watchlists.Clear();
        _positionTables.Clear();
        _orderTables.Clear();
        _tradeTables.Clear();
        var chart = CreateChartDocument("chart-1", "图表");
        var positions = CreateDocument("positions", "持仓", CreatePositionsTable());
        var orders = CreateDocument("orders", "委托", CreateOrdersTable());
        var trades = CreateDocument("trades", "成交", CreateTradesTable());

        _blotterDock = new DocumentDock
        {
            Id = "blotters",
            Title = "交易明细",
            Proportion = 0.32,
            VisibleDockables = CreateList<IDockable>(positions, orders, trades),
            ActiveDockable = Environment.GetEnvironmentVariable("TQSDK_BLOTTER") switch
            {
                "orders" => orders,
                "trades" => trades,
                _ => positions,
            },
        };
        _chartDock = new DocumentDock
        {
            Id = "charts",
            Title = "图表",
            Proportion = 0.68,
            VisibleDockables = CreateList<IDockable>(chart),
            ActiveDockable = chart,
        };

        var center = new ProportionalDock
        {
            Id = "center",
            Title = "中央区域",
            Orientation = Dock.Model.Core.Orientation.Vertical,
            VisibleDockables = CreateList<IDockable>(
                _chartDock,
                new ProportionalDockSplitter(),
                _blotterDock),
        };

        var watchlist = CreateTool("watchlist", "自选", CreateWatchlistContent());
        var quote = CreateTool("quote", "行情", CreateQuoteContent());
        var tape = CreateTool("tape", "分笔", CreateTapeContent());
        var book = CreateTool("order-book", "盘口", CreateBookContent());
        var ticket = CreateTool("order-ticket", "下单", CreateTicketContent());
        _leftDock = new ToolDock
        {
            Id = "left",
            Title = "左侧",
            Alignment = Alignment.Left,
            Proportion = 0.2,
            VisibleDockables = CreateList<IDockable>(watchlist),
            ActiveDockable = watchlist,
        };
        _quoteDock = new ToolDock
        {
            Id = "right-quote",
            Title = "行情",
            Alignment = Alignment.Top,
            Proportion = 0.24,
            VisibleDockables = CreateList<IDockable>(quote),
            ActiveDockable = quote,
        };
        _tapeDock = new ToolDock
        {
            Id = "right-tape",
            Title = "分笔",
            Alignment = Alignment.Top,
            Proportion = 0.13,
            VisibleDockables = CreateList<IDockable>(tape),
            ActiveDockable = tape,
        };
        _bookDock = new ToolDock
        {
            Id = "right-book",
            Title = "盘口",
            Alignment = Alignment.Top,
            Proportion = 0.33,
            VisibleDockables = CreateList<IDockable>(book),
            ActiveDockable = book,
        };
        _rightDock = new ToolDock
        {
            Id = "right",
            Title = "下单",
            Alignment = Alignment.Top,
            Proportion = 0.30,
            VisibleDockables = CreateList<IDockable>(ticket),
            ActiveDockable = ticket,
        };
        var rightRail = new ProportionalDock
        {
            Id = "right-rail",
            Title = "右侧",
            Orientation = Dock.Model.Core.Orientation.Vertical,
            Proportion = 0.25,
            VisibleDockables = CreateList<IDockable>(
                _quoteDock,
                new ProportionalDockSplitter(),
                _tapeDock,
                new ProportionalDockSplitter(),
                _bookDock,
                new ProportionalDockSplitter(),
                _rightDock),
        };

        var main = new ProportionalDock
        {
            Id = "main",
            Title = "主布局",
            Orientation = Dock.Model.Core.Orientation.Horizontal,
            VisibleDockables = CreateList<IDockable>(
                _leftDock,
                new ProportionalDockSplitter(),
                center,
                new ProportionalDockSplitter(),
                rightRail),
        };

        var root = (RootDock)CreateRootDock();
        root.Id = "root";
        root.Title = "TQSDK Workspace";
        root.VisibleDockables = CreateList<IDockable>(main);
        root.DefaultDockable = main;
        root.ActiveDockable = main;
        return root;
    }

    public override void InitLayout(IDockable layout)
    {
        base.InitLayout(layout);
        if (layout is null) return;
        foreach (var dockable in EnumerateDockables(layout))
        {
            switch (dockable)
            {
                case DocumentDock { Id: "charts" } charts:
                    _chartDock = charts;
                    break;
                case DocumentDock { Id: "blotters" } blotters:
                    _blotterDock = blotters;
                    break;
                case ToolDock { Id: "left" } left:
                    _leftDock = left;
                    break;
                case ToolDock { Id: "right" } right:
                    _rightDock = right;
                    break;
                case ToolDock { Id: "right-quote" } quote:
                    _quoteDock = quote;
                    break;
                case ToolDock { Id: "right-book" } book:
                    _bookDock = book;
                    break;
                case ToolDock { Id: "right-tape" } tape:
                    _tapeDock = tape;
                    break;
                case Document { Content: null } document:
                    document.Content = CreateContentFor(document.Id, document.Title);
                    break;
                case Tool { Content: null } tool:
                    tool.Content = CreateContentFor(tool.Id, tool.Title);
                    break;
            }
        }
        ApplyTheme();
        RefreshCharts();
    }

    public void RefreshCharts()
    {
        var scene = _context.SceneProvider();
        foreach (var chart in _charts)
        {
            chart.SetScene(scene);
        }
        var quote = _context.QuoteProvider();
        foreach (var widget in _quotes) widget.Update(quote);
        foreach (var widget in _books) widget.Update(quote);
        foreach (var widget in _tapes) widget.Update(quote);
        foreach (var widget in _tickets) widget.Update();
        foreach (var widget in _watchlists) widget.Update();
        foreach (var table in _positionTables) table.SetRows(_context.ViewModel.Positions);
        foreach (var table in _orderTables) table.SetRows(_context.ViewModel.Orders);
        foreach (var table in _tradeTables) table.SetRows(_context.ViewModel.Trades);
    }

    public string AddWidget(string kind)
    {
        switch (kind)
        {
            case "chart":
                if (_chartDock is null) return "图表容器未就绪";
                if (_charts.Count >= 8) return "最多 8 个图表";
                var id = $"chart-{++_nextChart}";
                var document = CreateChartDocument(id, $"图表 {_nextChart}");
                AddDockable(_chartDock, document);
                SetActiveDockable(document);
                return "已添加图表";
            case "watchlist":
                if (_leftDock is null) return "自选容器未就绪";
                if (_watchlists.Count >= 4) return "最多 4 个自选列表";
                var watchlist = CreateTool($"watchlist-{Guid.NewGuid():N}"[..18], "自选", CreateWatchlistContent());
                AddDockable(_leftDock, watchlist);
                SetActiveDockable(watchlist);
                return "已添加自选";
            case "order-ticket":
                if (_rightDock is null) return "下单容器未就绪";
                if (_tickets.Count >= 4) return "最多 4 个下单板";
                var ticket = CreateTool($"order-ticket-{Guid.NewGuid():N}"[..22], "下单", CreateTicketContent());
                AddDockable(_rightDock, ticket);
                SetActiveDockable(ticket);
                return "已添加下单板";
            case "quote":
                if (_quoteDock is null) return "行情容器未就绪";
                if (_quotes.Count >= 4) return "最多 4 个行情窗口";
                var quote = CreateTool($"quote-{Guid.NewGuid():N}"[..18], "行情", CreateQuoteContent());
                AddDockable(_quoteDock, quote);
                SetActiveDockable(quote);
                return "已添加行情";
            case "tape":
                if (_tapeDock is null) return "分笔容器未就绪";
                if (_tapes.Count >= 4) return "最多 4 个分笔窗口";
                var tape = CreateTool($"tape-{Guid.NewGuid():N}"[..18], "分笔", CreateTapeContent());
                AddDockable(_tapeDock, tape);
                SetActiveDockable(tape);
                return "已添加分笔";
            case "order-book":
                if (_bookDock is null) return "盘口容器未就绪";
                if (_books.Count >= 4) return "最多 4 个盘口窗口";
                var book = CreateTool($"order-book-{Guid.NewGuid():N}"[..22], "盘口", CreateBookContent());
                AddDockable(_bookDock, book);
                SetActiveDockable(book);
                return "已添加盘口";
            case "positions":
                if (_blotterDock is null || _blotterDock.VisibleDockables?.Count >= 8)
                    return "交易明细最多 8 个页签";
                AddBlotter("positions", "持仓", CreatePositionsTable());
                return "已添加持仓";
            case "orders":
                if (_blotterDock is null || _blotterDock.VisibleDockables?.Count >= 8)
                    return "交易明细最多 8 个页签";
                AddBlotter("orders", "委托", CreateOrdersTable());
                return "已添加委托";
            case "trades":
                if (_blotterDock is null || _blotterDock.VisibleDockables?.Count >= 8)
                    return "交易明细最多 8 个页签";
                AddBlotter("trades", "成交", CreateTradesTable());
                return "已添加成交";
            default:
                return $"未知组件：{kind}";
        }
    }

    private void AddBlotter(string id, string title, object content)
    {
        if (_blotterDock is null) return;
        var document = CreateDocument($"{id}-{Guid.NewGuid():N}"[..20], title, content);
        AddDockable(_blotterDock, document);
        SetActiveDockable(document);
    }

    private Document CreateChartDocument(string id, string title) =>
        CreateDocument(id, title, CreateChartContent());

    private static Document CreateDocument(string id, string title, object content) =>
        new() { Id = id, Title = title, Content = content };

    private static Tool CreateTool(string id, string title, object content) =>
        new() { Id = id, Title = title, Content = content };

    private object CreateContentFor(string id, string title)
    {
        if (id.StartsWith("chart-", StringComparison.Ordinal)) return CreateChartContent();
        if (id.StartsWith("watchlist", StringComparison.Ordinal)) return CreateWatchlistContent();
        if (id.StartsWith("order-ticket", StringComparison.Ordinal)) return CreateTicketContent();
        if (id.StartsWith("quote", StringComparison.Ordinal)) return CreateQuoteContent();
        if (id.StartsWith("order-book", StringComparison.Ordinal)) return CreateBookContent();
        if (id.StartsWith("tape", StringComparison.Ordinal)) return CreateTapeContent();
        if (id.StartsWith("positions", StringComparison.Ordinal)) return CreatePositionsTable();
        if (id.StartsWith("orders", StringComparison.Ordinal)) return CreateOrdersTable();
        if (id.StartsWith("trades", StringComparison.Ordinal)) return CreateTradesTable();
        return new TextBlock
        {
            Text = $"未知组件：{title}",
            Foreground = AppTheme.Muted,
            Margin = new Thickness(12),
        };
    }

    private object CreateChartContent()
    {
        var chart = new WorkspaceChartWidget();
        chart.PaneResizeRequested += (_, args) => _context.ResizeChartPanes(args.Heights);
        chart.PeriodStepRequested += (_, direction) => _context.StepPeriod(direction);
        _charts.Add(chart);
        return chart;
    }

    private object CreateWatchlistContent()
    {
        var widget = new WorkspaceWatchlistWidget(_context);
        _watchlists.Add(widget);
        widget.Update();
        return widget;
    }

    private object CreateQuoteContent()
    {
        var widget = new WorkspaceQuoteWidget();
        _quotes.Add(widget);
        widget.Update(_context.QuoteProvider());
        return widget;
    }

    private object CreateTapeContent()
    {
        var widget = new WorkspaceTapeWidget();
        _tapes.Add(widget);
        widget.Update(_context.QuoteProvider());
        return widget;
    }

    private object CreateBookContent()
    {
        var widget = new WorkspaceOrderBookWidget((price, side) =>
        {
            foreach (var ticket in _tickets)
            {
                ticket.SetPrice(price, side);
            }
        });
        _books.Add(widget);
        widget.Update(_context.QuoteProvider());
        return widget;
    }

    private object CreateTicketContent()
    {
        var widget = new WorkspaceOrderTicketWidget(_context);
        _tickets.Add(widget);
        widget.Update();
        return widget;
    }

    /// <summary>
    /// 自研布局引擎使用的组件入口；返回“纯内容控件”，不创建 Dock 容器。
    /// 组件仍由本工厂的刷新列表统一驱动，便于自研页面复用现有工作区组件。
    /// </summary>
    internal Control CreateComponentContent(string component) => component switch
    {
        "chart" => (Control)CreateChartContent(),
        "watchlist" => (Control)CreateWatchlistContent(),
        "quote" => (Control)CreateQuoteContent(),
        "tape" => (Control)CreateTapeContent(),
        "order-book" => (Control)CreateBookContent(),
        "order-ticket" => (Control)CreateTicketContent(),
        "positions" => (Control)CreatePositionsTable(),
        "orders" => (Control)CreateOrdersTable(),
        "trades" => (Control)CreateTradesTable(),
        "blotter" => CreateBlotterContent(),
        _ => (Control)CreateQuoteContent(),
    };

    internal Control CreateBlotterContent()
    {
        var tabs = new TabControl { Padding = new Thickness(0) };
        tabs.Items.Add(new TabItem { Header = "持仓", Content = CreatePositionsTable() });
        tabs.Items.Add(new TabItem { Header = "委托", Content = CreateOrdersTable() });
        tabs.Items.Add(new TabItem { Header = "成交", Content = CreateTradesTable() });
        return tabs;
    }

    private static IEnumerable<IDockable> EnumerateDockables(IDockable dockable)
    {
        yield return dockable;
        if (dockable is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (var child in dock.VisibleDockables)
            {
                foreach (var nested in EnumerateDockables(child))
                {
                    yield return nested;
                }
            }
        }
    }
}
