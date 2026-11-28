using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Table;

namespace TqSdk.Desktop;

internal sealed partial class WorkspaceComponentFactory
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
    private readonly List<StrategyChartWidget> _strategyCharts = [];

    /// <summary>供导出/自检访问已创建的首张表；正常 UI 走 RefreshCharts。</summary>
    internal TradingTableView<PositionRow>? FirstPositionTable => _positionTables.FirstOrDefault();
    internal TradingTableView<OrderRow>? FirstOrderTable => _orderTables.FirstOrDefault();
    internal TradingTableView<TradeRow>? FirstTradeTable => _tradeTables.FirstOrDefault();

    public WorkspaceComponentFactory(WorkspaceContext context, TableLayoutStore? tableLayouts = null)
    {
        _context = context;
        _tableLayouts = tableLayouts;
        ApplyTheme();
    }

    public void ApplyTheme()
    {
        foreach (var chart in _charts) chart.ApplyTheme();
        foreach (var chart in _strategyCharts) chart.ApplyTheme();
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
    /// 自研布局引擎使用的组件入口；返回“纯内容控件”，不创建旧容器。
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
        "strategy-list" => new StrategyListWidget(_context.Strategy),
        "strategy-chart" => CreateStrategyChartContent(),
        "strategy-monitor" => new StrategyMonitorWidget(_context.Strategy),
        _ => (Control)CreateQuoteContent(),
    };

    private Control CreateStrategyChartContent()
    {
        var chart = new StrategyChartWidget(_context.Strategy);
        chart.ApplyTheme();
        _strategyCharts.Add(chart);
        return chart;
    }

    internal Control CreateBlotterContent()
    {
        var tabs = new TabControl { Padding = new Thickness(0) };
        tabs.Items.Add(new TabItem { Header = "持仓", Content = CreatePositionsTable() });
        tabs.Items.Add(new TabItem { Header = "委托", Content = CreateOrdersTable() });
        tabs.Items.Add(new TabItem { Header = "成交", Content = CreateTradesTable() });
        return tabs;
    }

}
