using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// T 型期权报价：中间行权价，左侧 CALL、右侧 PUT，逐行对齐。
/// 不依赖第三方表格组件；行数按最近到期 + 最近 60 档行权价控制，
/// 点击任一侧行打开对应期权图表。
/// </summary>
internal sealed class OptionTQuoteControl : UserControl
{
    private static readonly string[] CallHeaders =
        ["Vega", "Theta", "Gamma", "Delta", "持仓", "成交量", "IV", "涨跌", "最新"];
    private static readonly string[] PutHeaders =
        ["最新", "涨跌", "IV", "成交量", "持仓", "Delta", "Gamma", "Theta", "Vega"];
    private static readonly string[] Columns =
        ["*", "*", "*", "*", "*", "*", "*", "*", "*", "76", "*", "*", "*", "*", "*", "*", "*", "*", "*"];

    private readonly Action<string> _openOption;
    private readonly Action<OptionRow, bool, bool> _toggleOption;
    private readonly Grid _body;
    private readonly List<RowUi> _rows = [];
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);

    public OptionTQuoteControl(
        Action<string> openOption,
        Action<OptionRow, bool, bool> toggleOption)
    {
        _openOption = openOption;
        _toggleOption = toggleOption;
        var header = BuildHeader();
        _body = new Grid
        {
            RowDefinitions = new RowDefinitions(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var scroll = new ScrollViewer
        {
            Content = _body,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("46,*"),
            Children = { header, scroll },
        };
        Grid.SetRow(scroll, 1);
        Content = root;
    }

    public void SetChain(IReadOnlyList<OptionRow> calls, IReadOnlyList<OptionRow> puts)
    {
        _rows.Clear();
        _body.Children.Clear();
        _body.RowDefinitions.Clear();
        var callByStrike = calls.ToDictionary(row => row.Strike);
        var putByStrike = puts.ToDictionary(row => row.Strike);
        var strikes = callByStrike.Keys.Concat(putByStrike.Keys)
            .Distinct()
            .OrderBy(value => value)
            .ToList();
        for (var index = 0; index < strikes.Count; index++)
        {
            var strike = strikes[index];
            callByStrike.TryGetValue(strike, out var call);
            putByStrike.TryGetValue(strike, out var put);
            var row = BuildRow(call, put, strike, index);
            Grid.SetRow(row.Border, index);
            _body.RowDefinitions.Add(new RowDefinition(new GridLength(24)));
            _body.Children.Add(row.Border);
            _rows.Add(row);
        }
    }

    public void SetSelected(IEnumerable<string> ids)
    {
        _selected.Clear();
        foreach (var id in ids) _selected.Add(id);
        foreach (var row in _rows)
        {
            if (row.Call is not null && row.CallCheck is not null)
                row.CallCheck.IsChecked = _selected.Contains(row.Call.InstrumentId);
            if (row.Put is not null && row.PutCheck is not null)
                row.PutCheck.IsChecked = _selected.Contains(row.Put.InstrumentId);
        }
    }

    public void UpdateQuotes(Func<string, QuoteSnapshot?> lookup)
    {
        foreach (var row in _rows)
        {
            row.Call?.Update(lookup(row.Call.InstrumentId));
            row.Put?.Update(lookup(row.Put.InstrumentId));
            UpdateSide(row.Call, row.CallCells, isCall: true);
            UpdateSide(row.Put, row.PutCells, isCall: false);
        }
    }

    private static void UpdateSide(OptionRow? row, IReadOnlyList<TextBlock> cells, bool isCall)
    {
        if (row is null || cells.Count < 9) return;
        if (isCall)
        {
            cells[0].Text = row.Vega;
            cells[1].Text = row.Theta;
            cells[2].Text = row.Gamma;
            cells[3].Text = row.Delta;
            cells[4].Text = row.OpenInterest;
            cells[5].Text = row.Volume;
            cells[6].Text = row.Iv;
            cells[7].Text = row.Change;
            cells[8].Text = row.Last;
            cells[7].Foreground = row.Tone;
            cells[8].Foreground = row.Tone;
        }
        else
        {
            cells[0].Text = row.Last;
            cells[1].Text = row.Change;
            cells[2].Text = row.Iv;
            cells[3].Text = row.Volume;
            cells[4].Text = row.OpenInterest;
            cells[5].Text = row.Delta;
            cells[6].Text = row.Gamma;
            cells[7].Text = row.Theta;
            cells[8].Text = row.Vega;
            cells[0].Foreground = row.Tone;
            cells[1].Foreground = row.Tone;
        }
    }

    private RowUi BuildRow(OptionRow? call, OptionRow? put, double strike, int index)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(',', Columns)),
            Background = index % 2 == 0 ? Brushes.Transparent : AppTheme.PanelAlt,
        };
        var callCells = new List<TextBlock>();
        var putCells = new List<TextBlock>();
        for (var column = 0; column < 9; column++)
        {
            var cell = Cell(call, column, isCall: true);
            callCells.Add(cell);
            grid.Children.Add(cell);
            Grid.SetColumn(cell, column);
        }
        var strikeCell = new TextBlock
        {
            Text = strike.ToString("0.###"),
            FontFamily = AppTheme.UiFontFamily,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Gold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = AppTheme.HeaderActive,
        };
        grid.Children.Add(strikeCell);
        Grid.SetColumn(strikeCell, 9);
        for (var column = 0; column < 9; column++)
        {
            var cell = Cell(put, column, isCall: false);
            putCells.Add(cell);
            grid.Children.Add(cell);
            Grid.SetColumn(cell, 10 + column);
        }
        var callCheck = call is null ? null : SelectionCheck(call, isCall: true);
        if (callCheck is not null)
        {
            grid.Children.Add(callCheck);
            Grid.SetColumn(callCheck, 8);
        }
        var putCheck = put is null ? null : SelectionCheck(put, isCall: false);
        if (putCheck is not null)
        {
            grid.Children.Add(putCheck);
            Grid.SetColumn(putCheck, 10);
        }
        var border = new Border
        {
            Child = grid,
            Height = 24,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        border.PointerPressed += (_, args) =>
        {
            if (args.Source is Visual source
                && source.GetVisualAncestors().Prepend(source).OfType<CheckBox>().Any())
            {
                return;
            }
            var x = args.GetPosition(grid).X;
            var wingWidth = Math.Max(0, (grid.Bounds.Width - 76) / 2);
            var rowOption = x < wingWidth ? call : x > wingWidth + 76 ? put : null;
            if (rowOption is null) return;
            _openOption(rowOption.InstrumentId);
            args.Handled = true;
        };
        return new RowUi(border, call, put, callCells, putCells, callCheck, putCheck);
    }

    private CheckBox SelectionCheck(OptionRow row, bool isCall)
    {
        var check = new CheckBox
        {
            IsChecked = _selected.Contains(row.InstrumentId),
            FontSize = 10,
            Width = 16,
            Height = 18,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0),
        };
        ToolTip.SetTip(check, isCall ? "勾选 CALL 加入收益曲线" : "勾选 PUT 加入收益曲线");
        check.Click += (_, _) =>
        {
            var selected = check.IsChecked == true;
            if (selected) _selected.Add(row.InstrumentId);
            else _selected.Remove(row.InstrumentId);
            _toggleOption(row, isCall, selected);
        };
        return check;
    }

    private static TextBlock Cell(OptionRow? row, int column, bool isCall)
    {
        // 行数据由 UpdateSide 写入；这里只创建可复用控件。
        var text = row is null
            ? "--"
            : isCall
                ? column switch
                {
                    0 => row.Vega,
                    1 => row.Theta,
                    2 => row.Gamma,
                    3 => row.Delta,
                    4 => row.OpenInterest,
                    5 => row.Volume,
                    6 => row.Iv,
                    7 => row.Change,
                    _ => row.Last,
                }
                : column switch
                {
                    0 => row.Last,
                    1 => row.Change,
                    2 => row.Iv,
                    3 => row.Volume,
                    4 => row.OpenInterest,
                    5 => row.Delta,
                    6 => row.Gamma,
                    7 => row.Theta,
                    _ => row.Vega,
                };
        return new TextBlock
        {
            Text = text,
            FontFamily = AppTheme.UiFontFamily,
            FontSize = 11,
            Foreground = (isCall ? column is 7 or 8 : column is 0 or 1)
                ? row?.Tone ?? AppTheme.Muted
                : AppTheme.Text,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 7, 0),
        };
    }

    private static Control BuildHeader()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(',', Columns)),
            RowDefinitions = new RowDefinitions("18,26"),
            Background = AppTheme.Header,
        };
        var callGroup = HeaderLabel("CALL 认购", AppTheme.Up);
        callGroup.HorizontalAlignment = HorizontalAlignment.Left;
        callGroup.FontWeight = FontWeight.Bold;
        grid.Children.Add(callGroup);
        Grid.SetColumnSpan(callGroup, 9);
        var strikeGroup = HeaderLabel("行权价", AppTheme.Gold);
        strikeGroup.HorizontalAlignment = HorizontalAlignment.Center;
        strikeGroup.FontWeight = FontWeight.Bold;
        grid.Children.Add(strikeGroup);
        Grid.SetColumn(strikeGroup, 9);
        var putGroup = HeaderLabel("PUT 认沽", AppTheme.Down);
        putGroup.HorizontalAlignment = HorizontalAlignment.Right;
        putGroup.FontWeight = FontWeight.Bold;
        grid.Children.Add(putGroup);
        Grid.SetColumn(putGroup, 10);
        Grid.SetColumnSpan(putGroup, 9);
        for (var i = 0; i < CallHeaders.Length; i++)
        {
            var label = HeaderLabel(CallHeaders[i], AppTheme.Up);
            Grid.SetRow(label, 1);
            grid.Children.Add(label);
            Grid.SetColumn(label, i);
        }
        var strike = HeaderLabel("", AppTheme.Gold);
        Grid.SetRow(strike, 1);
        grid.Children.Add(strike);
        Grid.SetColumn(strike, 9);
        for (var i = 0; i < PutHeaders.Length; i++)
        {
            var label = HeaderLabel(PutHeaders[i], AppTheme.Down);
            Grid.SetRow(label, 1);
            grid.Children.Add(label);
            Grid.SetColumn(label, 10 + i);
        }
        return grid;
    }

    private static TextBlock HeaderLabel(string text, IBrush foreground) => new()
    {
        Text = text,
        FontSize = 10,
        FontWeight = FontWeight.SemiBold,
        Foreground = foreground,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(5, 0, 7, 0),
    };

    private sealed record RowUi(
        Border Border,
        OptionRow? Call,
        OptionRow? Put,
        IReadOnlyList<TextBlock> CallCells,
        IReadOnlyList<TextBlock> PutCells,
        CheckBox? CallCheck,
        CheckBox? PutCheck);
}
