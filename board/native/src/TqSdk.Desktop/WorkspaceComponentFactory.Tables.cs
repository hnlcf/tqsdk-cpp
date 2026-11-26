using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Table;

namespace TqSdk.Desktop;

/// <summary>
/// 工作区交易表：持仓/委托/成交的列定义、行操作与右键菜单。
/// 拆成 partial 文件，组件创建/刷新逻辑在 WorkspaceComponentFactory.cs。
/// </summary>
internal sealed partial class WorkspaceComponentFactory
{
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
                    Exportable = false,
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
                    Exportable = false,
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
            FontSize = UiTokens.Fonts.Caption,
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
            FontSize = UiTokens.Fonts.Caption,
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
        var request = await RollPositionWindow.ShowAsync(
            owner,
            row.Symbol,
            row.Volume,
            _context.ContractsForRoll(row.Symbol));
        if (request is null) return "已取消";
        var result = await _context.RollPosition(request);
        return result.Success ? "已提交" : "失败";
    }

    private void OpenSymbol(string symbol)
    {
        var name = _context.Watchlists.FindName(symbol) ?? symbol;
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

}
