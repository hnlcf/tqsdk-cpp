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

internal sealed class WorkspaceDockFactory : Factory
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
        TradingTableView<PositionRow>? built = null;
        var table = built = new TradingTableView<PositionRow>(
            "positions",
            new TableColumn<PositionRow>[]
            {
                new()
                {
                    Key = "symbol",
                    Header = "合约",
                    Width = 118,
                    Value = row => row.Symbol,
                },
                new()
                {
                    Key = "direction",
                    Header = "方向",
                    Width = 50,
                    Value = row => row.Direction,
                    Foreground = row => row.Direction == "多" ? WorkspaceText.Up : WorkspaceText.Down,
                },
                new()
                {
                    Key = "volume",
                    Header = "手数",
                    Width = 52,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Volume,
                    Format = "N0",
                },
                new()
                {
                    Key = "today",
                    Header = "今仓",
                    Width = 52,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.TodayVolume,
                    Format = "N0",
                },
                new()
                {
                    Key = "history",
                    Header = "昨仓",
                    Width = 52,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.HisVolume,
                    Format = "N0",
                },
                new()
                {
                    Key = "open",
                    Header = "开仓均价",
                    Width = 84,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.OpenPrice,
                    Format = "F1",
                },
                new()
                {
                    Key = "last",
                    Header = "最新价",
                    Width = 74,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.LastPrice,
                    Format = "F1",
                },
                new()
                {
                    Key = "margin",
                    Header = "保证金",
                    Width = 82,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Margin,
                    Format = "F0",
                },
                new()
                {
                    Key = "pnl",
                    Header = "浮动盈亏",
                    Width = 86,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.FloatProfit,
                    Format = "F2",
                    Foreground = row => row.FloatProfit switch
                    {
                        > 0 => WorkspaceText.Up,
                        < 0 => WorkspaceText.Down,
                        _ => WorkspaceText.Muted,
                    },
                },
                new()
                {
                    Key = "actions",
                    Header = "操作",
                    Width = 112,
                    CanSort = false,
                    Value = _ => null,
                    CellFactory = row => BuildPositionActions(row, built!),
                },
            },
            _tableLayouts,
            row => row.Symbol + "|" + row.Direction,
            AppTheme.TableTheme);
        table.SetEmptyText("暂无持仓");
        table.AddFilterToggle(
            "仅当前合约",
            row => string.Equals(row.Symbol, _context.SymbolProvider(), StringComparison.Ordinal));
        table.RowActivated += (_, row) => OpenSymbol(row.Symbol);
        table.ContextMenuFactory = row => CreatePositionMenu(row, table);
        _positionTables.Add(table);
        table.SetRows(_context.ViewModel.Positions);
        return table;
    }

    private object CreateOrdersTable()
    {
        var table = new TradingTableView<OrderRow>(
            "orders",
            new TableColumn<OrderRow>[]
            {
                new()
                {
                    Key = "time",
                    Header = "时间",
                    Width = 118,
                    Value = row => row.TimeText,
                },
                new()
                {
                    Key = "order_id",
                    Header = "订单号",
                    Width = 112,
                    Value = row => row.OrderId,
                },
                new()
                {
                    Key = "symbol",
                    Header = "合约",
                    Width = 104,
                    Value = row => row.Symbol,
                },
                new()
                {
                    Key = "direction",
                    Header = "方向",
                    Width = 48,
                    Value = row => row.Direction,
                    Foreground = row => row.Direction == "买" ? WorkspaceText.Up : WorkspaceText.Down,
                },
                new()
                {
                    Key = "offset",
                    Header = "开平",
                    Width = 44,
                    Value = row => row.Offset,
                },
                new()
                {
                    Key = "price",
                    Header = "价格",
                    Width = 76,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Price,
                    Format = "F1",
                },
                new()
                {
                    Key = "volume",
                    Header = "手数",
                    Width = 44,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Volume,
                    Format = "N0",
                },
                new()
                {
                    Key = "left",
                    Header = "剩余",
                    Width = 44,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.VolumeLeft,
                    Format = "N0",
                },
                new()
                {
                    Key = "type",
                    Header = "类型",
                    Width = 56,
                    Value = row => row.PriceType,
                },
                new()
                {
                    Key = "status",
                    Header = "状态",
                    Width = 76,
                    Value = row => row.Status,
                    Foreground = row => row switch
                    {
                        { IsError: true } => WorkspaceText.Up,
                        { IsDead: false } => WorkspaceText.Accent,
                        _ => WorkspaceText.Muted,
                    },
                },
                new()
                {
                    Key = "actions",
                    Header = "操作",
                    Width = 60,
                    CanSort = false,
                    Value = _ => null,
                    CellFactory = row => BuildCancelAction(row),
                },
                new()
                {
                    Key = "message",
                    Header = "消息",
                    Width = 142,
                    Value = row => row.LastMsg,
                    Tooltip = row => row.LastMsg,
                },
            },
            _tableLayouts,
            row => row.OrderId,
            AppTheme.TableTheme);
        table.SetEmptyText("暂无委托");
        table.AddFilterToggle("仅活动", row => !row.IsDead);
        table.RowActivated += (_, row) => OpenSymbol(row.Symbol);
        table.ContextMenuFactory = row => CreateOrderMenu(row, table);
        _orderTables.Add(table);
        table.SetRows(_context.ViewModel.Orders);
        return table;
    }

    private object CreateTradesTable()
    {
        var table = new TradingTableView<TradeRow>(
            "trades",
            new TableColumn<TradeRow>[]
            {
                new()
                {
                    Key = "time",
                    Header = "时间",
                    Width = 118,
                    Value = row => row.TimeText,
                },
                new()
                {
                    Key = "trade_id",
                    Header = "成交号",
                    Width = 96,
                    Value = row => row.TradeId,
                },
                new()
                {
                    Key = "order_id",
                    Header = "订单号",
                    Width = 112,
                    Value = row => row.OrderId,
                },
                new()
                {
                    Key = "symbol",
                    Header = "合约",
                    Width = 108,
                    Value = row => row.Symbol,
                },
                new()
                {
                    Key = "direction",
                    Header = "方向",
                    Width = 48,
                    Value = row => row.Direction,
                    Foreground = row => row.Direction == "买" ? WorkspaceText.Up : WorkspaceText.Down,
                },
                new()
                {
                    Key = "offset",
                    Header = "开平",
                    Width = 44,
                    Value = row => row.Offset,
                },
                new()
                {
                    Key = "price",
                    Header = "价格",
                    Width = 76,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Price,
                    Format = "F1",
                },
                new()
                {
                    Key = "volume",
                    Header = "手数",
                    Width = 46,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Volume,
                    Format = "N0",
                },
                new()
                {
                    Key = "commission",
                    Header = "手续费",
                    Width = 70,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Commission,
                    Format = "F2",
                },
            },
            _tableLayouts,
            row => row.TradeId,
            AppTheme.TableTheme);
        table.SetEmptyText("暂无成交");
        table.AddFilterToggle(
            "仅当前合约",
            row => string.Equals(row.Symbol, _context.SymbolProvider(), StringComparison.Ordinal));
        table.RowActivated += (_, row) => OpenSymbol(row.Symbol);
        table.ContextMenuFactory = row => CreateTradeMenu(row, table);
        _tradeTables.Add(table);
        table.SetRows(_context.ViewModel.Trades);
        return table;
    }

    private Control BuildPositionActions(PositionRow row, TradingTableView<PositionRow> table)
    {
        var panel = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 4, 0),
        };
        panel.Children.Add(ActionButton("反手", async () =>
        {
            var result = await _context.ReversePosition(row.Symbol);
            return result.Success ? "已提交" : "失败";
        }));
        panel.Children.Add(ActionButton("平", async () =>
        {
            var result = await _context.FlattenPositions(row.Symbol);
            return result.Success ? "已提交" : "失败";
        }));
        panel.Children.Add(ActionButton("移", async () => await RollAsync(row, table)));
        return panel;
    }

    private Control BuildCancelAction(OrderRow row)
    {
        var button = new Button
        {
            Content = row.IsDead ? "已结束" : "撤单",
            FontSize = 10,
            Height = 21,
            Padding = new Thickness(6, 0),
            Margin = new Thickness(0, 0, 4, 0),
            IsEnabled = !row.IsDead,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            var result = await _context.CancelOrder(row.OrderId);
            button.Content = result.Success ? "已撤" : "失败";
        };
        return button;
    }

    private static Button ActionButton(string text, Func<Task<string>> action)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 10,
            Height = 21,
            Padding = new Thickness(6, 0),
        };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try
            {
                button.Content = await action();
            }
            catch (Exception exception)
            {
                button.Content = exception.Message.Length > 6 ? "失败" : exception.Message;
            }
        };
        return button;
    }

    private ContextMenu CreatePositionMenu(PositionRow row, TradingTableView<PositionRow> table)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("打开K线", () => OpenSymbol(row.Symbol)));
        menu.Items.Add(MenuItem("反手", async () => await _context.ReversePosition(row.Symbol)));
        menu.Items.Add(MenuItem("平当前合约", async () => await _context.FlattenPositions(row.Symbol)));
        menu.Items.Add(MenuItem("移仓…", async () => await RollAsync(row, table)));
        return menu;
    }

    private ContextMenu CreateOrderMenu(OrderRow row, TradingTableView<OrderRow> table)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("打开K线", () => OpenSymbol(row.Symbol)));
        var cancel = MenuItem("撤单", async () => await _context.CancelOrder(row.OrderId));
        cancel.IsEnabled = !row.IsDead;
        menu.Items.Add(cancel);
        menu.Items.Add(MenuItem("复制订单号", () => CopyAsync(row.OrderId)));
        return menu;
    }

    private ContextMenu CreateTradeMenu(TradeRow row, TradingTableView<TradeRow> table)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("打开K线", () => OpenSymbol(row.Symbol)));
        menu.Items.Add(MenuItem("复制成交号", () => CopyAsync(row.TradeId)));
        menu.Items.Add(MenuItem("复制订单号", () => CopyAsync(row.OrderId)));
        return menu;
    }

    private static MenuItem MenuItem(string header, Func<Task> action)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) => await action();
        return item;
    }

    private static MenuItem MenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private async Task<string> RollAsync(PositionRow row, Control anchor)
    {
        var owner = TopLevel.GetTopLevel(anchor) as Window;
        if (owner is null) return "窗口未就绪";
        var request = await RollPositionWindow.ShowAsync(owner, row.Symbol, row.Volume);
        if (request is null) return "已取消";
        var result = await _context.RollPosition(request);
        return result.Success ? "已提交" : "失败";
    }

    private void OpenSymbol(string symbol)
    {
        var name = _context.Watchlist.FirstOrDefault(item => item.Symbol == symbol)?.Name ?? symbol;
        _context.OpenSymbol(symbol, name);
    }

    private static async Task CopyAsync(string text)
    {
        var clipboard = (Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null) return;
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText(text));
        await clipboard.SetDataAsync(data);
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
