using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using TqSdk.Chart.Avalonia;
using TqSdk.Chart.Core;

namespace TqSdk.WorkspaceSpike;

internal sealed class WorkspaceSpikeFactory : Factory
{
    private DocumentDock? _documentDock;
    private int _chartIndex = 1;

    public override IRootDock CreateLayout()
    {
        _chartIndex = 1;
        var chart = CreateDocument("chart-1", "SHFE.rb2701 · 1m", CreateChartContent());
        var positions = CreateDocument("positions", "持仓", CreateTableContent("持仓", ["SHFE.rb2701  多  1", "DCE.m2701  空  2"]));
        var orders = CreateDocument("orders", "委托", CreateTableContent("委托", ["r179...  BUY OPEN  ALIVE", "r179...  SELL CLOSE  ALIVE"]));
        var trades = CreateDocument("trades", "成交", CreateTableContent("成交", ["T179...  BUY 3800  1 手"]));

        var blotters = new DocumentDock
        {
            Id = "blotters",
            Title = "交易明细",
            Proportion = 0.32,
            VisibleDockables = CreateList<IDockable>(positions, orders, trades),
            ActiveDockable = positions,
        };

        var center = new ProportionalDock
        {
            Id = "center",
            Title = "中央区域",
            Orientation = Dock.Model.Core.Orientation.Vertical,
            VisibleDockables = CreateList<IDockable>(
                new DocumentDock
                {
                    Id = "charts",
                    Title = "图表",
                    Proportion = 0.68,
                    VisibleDockables = CreateList<IDockable>(chart),
                    ActiveDockable = chart,
                },
                new ProportionalDockSplitter(),
                blotters),
        };
        _documentDock = (DocumentDock)center.VisibleDockables![0]!;

        var watchlist = new Tool
        {
            Id = "watchlist",
            Title = "自选",
            Content = new Func<IServiceProvider, object>(_ => CreateWatchlistContent()),
        };
        var ticket = new Tool
        {
            Id = "order-ticket",
            Title = "下单",
            Content = new Func<IServiceProvider, object>(_ => CreateOrderTicketContent()),
        };

        var main = new ProportionalDock
        {
            Id = "main",
            Title = "主布局",
            Orientation = Dock.Model.Core.Orientation.Horizontal,
            VisibleDockables = CreateList<IDockable>(
                new ToolDock
                {
                    Id = "left",
                    Title = "左侧",
                    Alignment = Alignment.Left,
                    Proportion = 0.2,
                    VisibleDockables = CreateList<IDockable>(watchlist),
                    ActiveDockable = watchlist,
                },
                new ProportionalDockSplitter(),
                center,
                new ProportionalDockSplitter(),
                new ToolDock
                {
                    Id = "right",
                    Title = "右侧",
                    Alignment = Alignment.Right,
                    Proportion = 0.22,
                    VisibleDockables = CreateList<IDockable>(ticket),
                    ActiveDockable = ticket,
                }),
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
            if (dockable is Document { Content: null } document)
            {
                document.Content = new Func<IServiceProvider, object>(_ => CreatePlaceholderContent(document.Title));
            }
            else if (dockable is Tool { Content: null } tool)
            {
                tool.Content = new Func<IServiceProvider, object>(_ => CreatePlaceholderContent(tool.Title));
            }
            else if (dockable is DocumentDock { Id: "charts" } charts)
            {
                _documentDock = charts;
            }
        }
    }

    public void AddChartDocument()
    {
        if (_documentDock is null) return;
        var document = CreateDocument(
            $"chart-{_chartIndex + 1}",
            $"图表 {_chartIndex + 1}",
            CreateChartContent());
        _chartIndex++;
        AddDockable(_documentDock, document);
        SetActiveDockable(document);
        SetFocusedDockable(_documentDock, document);
    }

    private static Document CreateDocument(string id, string title, object content) =>
        new()
        {
            Id = id,
            Title = title,
            Content = new Func<IServiceProvider, object>(_ => content),
        };

    private static IEnumerable<IDockable> EnumerateDockables(IDockable dockable)
    {
        yield return dockable;
        if (dockable is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (var child in dock.VisibleDockables)
            {
                foreach (var nested in EnumerateDockables(child)) yield return nested;
            }
        }
    }

    private static object CreateChartContent()
    {
        var chart = new TqChartControl();
        var bars = GenerateBars(240);
        chart.SetScene(new ChartScene
        {
            Symbol = "SHFE.rb2701",
            PeriodLabel = "1m",
            PriceDecimals = 1,
            Bars = bars,
            Panes =
            [
                new ChartPane("main", "主图", ChartPaneKind.Main, 4.2),
                new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1.1),
            ],
            Series =
            [
                new ChartSeries(
                    "ema20",
                    "main",
                    "EMA20",
                    ChartSeriesKind.Line,
                    bars.Select(bar => bar.Close).ToArray(),
                    ChartColor.FromHex("#f0b90b"),
                    1.2),
            ],
        });
        return new Grid
        {
            RowDefinitions = new RowDefinitions("28,*"),
            Children =
            {
                new Border
                {
                    Background = Brush.Parse("#11161c"),
                    Child = new TextBlock
                    {
                        Text = "SHFE.rb2701  1m  自绘图表组件",
                        FontSize = 12,
                        Foreground = Brush.Parse("#d7dee8"),
                        Margin = new Thickness(10, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
                chart,
            },
        }.Also(grid => Grid.SetRow(grid.Children[1], 1));
    }

    private static object CreateWatchlistContent()
    {
        var list = new ListBox
        {
            Background = Brushes.Transparent,
            ItemsSource = new[] { "SHFE.rb2701  螺纹", "DCE.m2701  豆粕", "CZCE.SA701  纯碱", "CFFEX.IC2612  中证" },
        };
        return Panel("自选", list);
    }

    private static object CreateOrderTicketContent()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = "SHFE.rb2701", Foreground = Brush.Parse("#53b7ff") });
        panel.Children.Add(new TextBox { Text = "3062", PlaceholderText = "价格" });
        panel.Children.Add(new TextBox { Text = "1", PlaceholderText = "手数" });
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
        buttons.Children.Add(new Button { Content = "买入", Background = Brush.Parse("#e5484d") });
        var sell = new Button { Content = "卖出", Background = Brush.Parse("#2fbf71") };
        Grid.SetColumn(sell, 2);
        buttons.Children.Add(sell);
        panel.Children.Add(buttons);
        return Panel("下单", panel);
    }

    private static object CreateTableContent(string title, IReadOnlyList<string> rows) =>
        Panel(title, new ListBox { ItemsSource = rows, Background = Brushes.Transparent });

    private static object Panel(string title, Control content) => new Grid
    {
        RowDefinitions = new RowDefinitions("28,*"),
        Children =
        {
            new Border
            {
                Background = Brush.Parse("#11161c"),
                Child = new TextBlock
                {
                    Text = title,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush.Parse("#d7dee8"),
                    Margin = new Thickness(10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
            content,
        },
    }.Also(grid => Grid.SetRow(grid.Children[1], 1));

    private static object CreatePlaceholderContent(string title) => new Border
    {
        Background = Brush.Parse("#0f141a"),
        Child = new TextBlock
        {
            Text = title,
            Foreground = Brush.Parse("#8b98a8"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    private static Bar[] GenerateBars(int count)
    {
        var bars = new Bar[count];
        var random = new Random(42);
        var started = DateTimeOffset.UtcNow.AddMinutes(-count).ToUnixTimeMilliseconds();
        var previous = 3_800d;
        for (var i = 0; i < count; i++)
        {
            var open = previous;
            var close = Math.Max(10, open + (random.NextDouble() - 0.5) * 2.5);
            var high = Math.Max(open, close) + random.NextDouble() * 1.2;
            var low = Math.Min(open, close) - random.NextDouble() * 1.2;
            bars[i] = new Bar(started + i * 60_000L, open, high, low, close, 100 + random.NextInt64(0, 5000));
            previous = close;
        }
        return bars;
    }
}

internal static class ControlExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
