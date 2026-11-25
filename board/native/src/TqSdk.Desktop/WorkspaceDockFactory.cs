using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace TqSdk.Desktop;

internal sealed class WorkspaceDockFactory : Factory
{
    private readonly WorkspaceContext _context;
    private readonly List<WorkspaceChartWidget> _charts = [];
    private readonly List<WorkspaceQuoteWidget> _quotes = [];
    private readonly List<WorkspaceOrderBookWidget> _books = [];
    private readonly List<WorkspaceTapeWidget> _tapes = [];
    private readonly List<WorkspaceOrderTicketWidget> _tickets = [];
    private readonly List<WorkspaceWatchlistWidget> _watchlists = [];
    private DocumentDock? _chartDock;
    private DocumentDock? _blotterDock;
    private ToolDock? _leftDock;
    private ToolDock? _rightDock;
    private ToolDock? _quoteDock;
    private ToolDock? _bookDock;
    private ToolDock? _tapeDock;
    private int _nextChart = 1;

    public WorkspaceDockFactory(WorkspaceContext context)
    {
        _context = context;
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
            ActiveDockable = positions,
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
            Proportion = 0.26,
            VisibleDockables = CreateList<IDockable>(quote),
            ActiveDockable = quote,
        };
        _tapeDock = new ToolDock
        {
            Id = "right-tape",
            Title = "分笔",
            Alignment = Alignment.Top,
            Proportion = 0.10,
            VisibleDockables = CreateList<IDockable>(tape),
            ActiveDockable = tape,
        };
        _bookDock = new ToolDock
        {
            Id = "right-book",
            Title = "盘口",
            Alignment = Alignment.Top,
            Proportion = 0.32,
            VisibleDockables = CreateList<IDockable>(book),
            ActiveDockable = book,
        };
        _rightDock = new ToolDock
        {
            Id = "right",
            Title = "下单",
            Alignment = Alignment.Top,
            Proportion = 0.32,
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
    }

    public void AddWidget(string kind)
    {
        switch (kind)
        {
            case "chart":
                if (_chartDock is not null)
                {
                    var id = $"chart-{++_nextChart}";
                    var document = CreateChartDocument(id, $"图表 {_nextChart}");
                    AddDockable(_chartDock, document);
                    SetActiveDockable(document);
                }
                break;
            case "watchlist":
                if (_leftDock is not null)
                {
                    var tool = CreateTool($"watchlist-{Guid.NewGuid():N}"[..18], "自选", CreateWatchlistContent());
                    AddDockable(_leftDock, tool);
                    SetActiveDockable(tool);
                }
                break;
            case "order-ticket":
                if (_rightDock is not null)
                {
                    var tool = CreateTool($"order-ticket-{Guid.NewGuid():N}"[..22], "下单", CreateTicketContent());
                    AddDockable(_rightDock, tool);
                    SetActiveDockable(tool);
                }
                break;
            case "quote":
                if (_quoteDock is not null)
                {
                    var tool = CreateTool($"quote-{Guid.NewGuid():N}"[..18], "行情", CreateQuoteContent());
                    AddDockable(_quoteDock, tool);
                    SetActiveDockable(tool);
                }
                break;
            case "tape":
                if (_tapeDock is not null)
                {
                    var tool = CreateTool($"tape-{Guid.NewGuid():N}"[..18], "分笔", CreateTapeContent());
                    AddDockable(_tapeDock, tool);
                    SetActiveDockable(tool);
                }
                break;
            case "order-book":
                if (_bookDock is not null)
                {
                    var tool = CreateTool($"order-book-{Guid.NewGuid():N}"[..22], "盘口", CreateBookContent());
                    AddDockable(_bookDock, tool);
                    SetActiveDockable(tool);
                }
                break;
            case "positions":
                AddBlotter("positions", "持仓", CreatePositionsTable());
                break;
            case "orders":
                AddBlotter("orders", "委托", CreateOrdersTable());
                break;
            case "trades":
                AddBlotter("trades", "成交", CreateTradesTable());
                break;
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
            Foreground = Brush.Parse("#8b98a8"),
            Margin = new Thickness(12),
        };
    }

    private object CreateChartContent()
    {
        var chart = new WorkspaceChartWidget();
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

    private object CreatePositionsTable()
    {
        var table = CreateTable(_context.ViewModel.Positions);
        AddColumn(table, "合约", "Symbol", 130);
        AddColumn(table, "方向", "Direction", 50);
        AddColumn(table, "手数", "Volume", 55, HorizontalAlignment.Right);
        AddColumn(table, "开仓均价", "OpenPrice", 80, HorizontalAlignment.Right, "F1");
        AddColumn(table, "最新价", "LastPrice", 80, HorizontalAlignment.Right, "F1");
        AddColumn(table, "保证金", "Margin", 85, HorizontalAlignment.Right, "F0");
        AddColumn(table, "浮动盈亏", "FloatProfit", 90, HorizontalAlignment.Right, "F2");
        table.Columns.Add(new TableViewColumn
        {
            Header = "操作",
            Width = new GridLength(92),
            CellTemplate = new FuncDataTemplate<PositionRow>((row, _) =>
            {
                var reverse = new Button
                {
                    Content = "反手",
                    FontSize = 10,
                    Height = 22,
                    Padding = new Thickness(5, 0),
                };
                reverse.Click += async (_, _) =>
                {
                    var result = await _context.ReversePosition(row.Symbol);
                    reverse.Content = result.Success ? "已提交" : "失败";
                    reverse.IsEnabled = false;
                };
                var flatten = new Button
                {
                    Content = "平",
                    FontSize = 10,
                    Height = 22,
                    Padding = new Thickness(5, 0),
                    Margin = new Thickness(4, 0, 0, 0),
                };
                flatten.Click += async (_, _) =>
                {
                    var result = await _context.FlattenPositions(row.Symbol);
                    flatten.Content = result.Success ? "已提交" : "失败";
                    flatten.IsEnabled = false;
                };
                return new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 4,
                    Children = { reverse, flatten },
                };
            }, supportsRecycling: true),
        });
        return table;
    }

    private object CreateOrdersTable()
    {
        var table = CreateTable(_context.ViewModel.Orders);
        AddColumn(table, "时间", "TimeText", 130);
        AddColumn(table, "订单号", "OrderId", 120);
        AddColumn(table, "合约", "Symbol", 120);
        AddColumn(table, "方向", "Direction", 50);
        AddColumn(table, "开平", "Offset", 50);
        AddColumn(table, "价格", "Price", 75, HorizontalAlignment.Right, "F1");
        AddColumn(table, "手数", "Volume", 55, HorizontalAlignment.Right);
        AddColumn(table, "剩余", "VolumeLeft", 55, HorizontalAlignment.Right);
        AddColumn(table, "类型", "PriceType", 70);
        AddColumn(table, "状态", "Status", 90);
        table.Columns.Add(new TableViewColumn
        {
            Header = "操作",
            Width = new GridLength(64),
            CellTemplate = new FuncDataTemplate<OrderRow>((row, _) =>
            {
                var button = new Button
                {
                    Content = row.IsDead ? "已结束" : "撤单",
                    FontSize = 11,
                    Height = 24,
                    Padding = new Thickness(6, 0),
                    IsEnabled = !row.IsDead,
                };
                button.Click += async (_, _) =>
                {
                    var result = await _context.CancelOrder(row.OrderId);
                    button.Content = result.Success ? "已撤" : "失败";
                    button.IsEnabled = false;
                };
                return button;
            }, supportsRecycling: true),
        });
        return table;
    }

    private object CreateTradesTable()
    {
        var table = CreateTable(_context.ViewModel.Trades);
        AddColumn(table, "时间", "TimeText", 130);
        AddColumn(table, "成交号", "TradeId", 120);
        AddColumn(table, "合约", "Symbol", 120);
        AddColumn(table, "方向", "Direction", 50);
        AddColumn(table, "开平", "Offset", 50);
        AddColumn(table, "价格", "Price", 75, HorizontalAlignment.Right, "F1");
        AddColumn(table, "手数", "Volume", 55, HorizontalAlignment.Right);
        return table;
    }

    private static TableView CreateTable(System.Collections.IEnumerable items) =>
        new()
        {
            ItemsSource = items,
            CanUserResizeColumns = true,
            Background = Brushes.Transparent,
            FontSize = 12,
        };

    private static void AddColumn(
        TableView table,
        string header,
        string path,
        double width,
        HorizontalAlignment alignment = HorizontalAlignment.Left,
        string? format = null)
    {
        var binding = new Binding(path);
        if (format is not null) binding.StringFormat = "{0:" + format + "}";
        table.Columns.Add(new TableViewColumn
        {
            Header = header,
            Binding = binding,
            Width = new GridLength(width),
            HorizontalContentAlignment = alignment,
        });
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
