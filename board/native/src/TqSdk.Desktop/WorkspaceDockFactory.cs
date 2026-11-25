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
    private DocumentDock? _chartDock;
    private DocumentDock? _blotterDock;
    private ToolDock? _leftDock;
    private ToolDock? _rightDock;
    private int _nextChart = 1;

    public WorkspaceDockFactory(WorkspaceContext context)
    {
        _context = context;
    }

    public override IRootDock CreateLayout()
    {
        _nextChart = 1;
        _charts.Clear();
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
        var ticket = CreateTool("order-ticket", "下单", CreateOrderTicketContent());
        _leftDock = new ToolDock
        {
            Id = "left",
            Title = "左侧",
            Alignment = Alignment.Left,
            Proportion = 0.2,
            VisibleDockables = CreateList<IDockable>(watchlist),
            ActiveDockable = watchlist,
        };
        _rightDock = new ToolDock
        {
            Id = "right",
            Title = "右侧",
            Alignment = Alignment.Right,
            Proportion = 0.22,
            VisibleDockables = CreateList<IDockable>(ticket),
            ActiveDockable = ticket,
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
                _rightDock),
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
                    var tool = CreateTool($"order-ticket-{Guid.NewGuid():N}"[..22], "下单", CreateOrderTicketContent());
                    AddDockable(_rightDock, tool);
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
        if (id.StartsWith("order-ticket", StringComparison.Ordinal)) return CreateOrderTicketContent();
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
        var list = new ListBox
        {
            Background = Brushes.Transparent,
            ItemsSource = _context.Watchlist,
            ItemTemplate = new FuncDataTemplate<WatchItem>((item, _) => new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = item.Symbol,
                        Foreground = Brush.Parse("#d8e1ea"),
                        FontFamily = new FontFamily("monospace"),
                        FontSize = 12,
                    },
                    new TextBlock
                    {
                        Text = item.Name,
                        Foreground = Brush.Parse("#697887"),
                        FontSize = 11,
                        Margin = new Thickness(8, 0, 0, 0),
                        [Grid.ColumnProperty] = 1,
                    },
                },
            }, supportsRecycling: true),
        };
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is WatchItem item)
            {
                _context.OpenSymbol(item.Symbol, item.Name);
            }
        };
        return list;
    }

    private object CreateOrderTicketContent()
    {
        var symbol = _context.SymbolProvider();
        var scene = _context.SceneProvider();
        var price = scene.Bars.Count > 0 ? scene.Bars[^1].Close : 0;
        var message = new TextBlock
        {
            Text = "",
            FontSize = 11,
            Foreground = Brush.Parse("#9fb2c5"),
            TextWrapping = TextWrapping.Wrap,
        };
        var priceBox = new TextBox
        {
            Text = price.ToString("F1"),
            PlaceholderText = "价格",
            FontSize = 12,
            Height = 28,
        };
        var volumeBox = new TextBox
        {
            Text = "1",
            PlaceholderText = "手数",
            FontSize = 12,
            Height = 28,
        };
        var offsetBox = new ComboBox
        {
            SelectedIndex = 0,
            Height = 26,
            FontSize = 12,
            ItemsSource = new[] { "开仓", "平仓", "平今", "平昨" },
        };
        var buy = new Button
        {
            Content = "买入",
            Background = Brush.Parse("#f6465d"),
            Foreground = Brushes.White,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var sell = new Button
        {
            Content = "卖出",
            Background = Brush.Parse("#0ecb81"),
            Foreground = Brush.Parse("#04120c"),
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,8,*"),
            Children = { buy, sell },
        };
        Grid.SetColumn(sell, 2);
        buy.Click += async (_, _) => await SubmitAsync("BUY");
        sell.Click += async (_, _) => await SubmitAsync("SELL");

        return new StackPanel
        {
            Margin = new Thickness(10),
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = symbol,
                    FontFamily = new FontFamily("monospace"),
                    Foreground = Brush.Parse("#4f8cff"),
                    FontSize = 12,
                },
                new TextBlock { Text = "价格", Foreground = Brush.Parse("#697887"), FontSize = 11 },
                priceBox,
                new TextBlock { Text = "手数", Foreground = Brush.Parse("#697887"), FontSize = 11 },
                volumeBox,
                offsetBox,
                buttons,
                message,
            },
        };

        async Task SubmitAsync(string direction)
        {
            if (!double.TryParse(priceBox.Text, out var parsedPrice)
                || !long.TryParse(volumeBox.Text, out var parsedVolume))
            {
                message.Text = "请输入有效价格和手数";
                return;
            }
            var offset = offsetBox.SelectedIndex switch
            {
                1 => "CLOSE",
                2 => "CLOSETODAY",
                3 => "CLOSEYESTERDAY",
                _ => "OPEN",
            };
            buy.IsEnabled = false;
            sell.IsEnabled = false;
            try
            {
                var result = await _context.SubmitOrder(direction, parsedPrice, parsedVolume, offset);
                message.Text = result.Message;
            }
            finally
            {
                buy.IsEnabled = true;
                sell.IsEnabled = true;
            }
        }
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
        AddColumn(table, "状态", "Status", 90);
        table.Columns.Add(new TableViewColumn
        {
            Header = "操作",
            Width = new GridLength(64),
            CellTemplate = new FuncDataTemplate<OrderRow>((row, _) =>
            {
                var button = new Button { Content = "撤单", FontSize = 11, Height = 24, Padding = new Thickness(6, 0) };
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
