using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>T 型报价中一条腿的勾选状态：合约与买/卖方向。</summary>
internal readonly record struct OptionLegSelection(string InstrumentId, bool IsLong);

/// <summary>
/// T 型期权报价：中间行权价，左侧 CALL、右侧 PUT，逐行对齐。
/// CALL/PUT 两侧各有“买/卖”两个勾选列，用于同时构造多空期权组合；
/// 不依赖第三方表格组件；行数按最近到期 + 最近 60 档行权价控制，
/// 点击数据区域打开对应期权图表。
/// </summary>
internal sealed class OptionTQuoteControl : UserControl
{
    private const double CheckColumnWidth = 32;
    private const double StrikeColumnWidth = 76;
    private const double DefaultRowHeight = 26;
    private const double CompactRowHeight = 22;
    private static readonly Dictionary<string, string> ColumnLabels = new(StringComparer.Ordinal)
    {
        ["vega"] = "Vega",
        ["theta"] = "Theta",
        ["gamma"] = "Gamma",
        ["delta"] = "Delta",
        ["oi"] = "持仓",
        ["volume"] = "成交量",
        ["iv"] = "IV",
        ["change"] = "涨跌",
        ["last"] = "最新",
    };
    private static readonly HashSet<string> GreekColumns =
        new(["vega", "theta", "gamma", "delta"], StringComparer.Ordinal);
    private readonly Action<string> _openOption;
    private readonly Action<OptionRow, bool, bool, bool> _toggleOption;
    private readonly Grid _body;
    private readonly ScrollViewer _scroll;
    private readonly ContentControl _headerHost = new();
    private readonly HashSet<string> _hiddenColumns = new(StringComparer.Ordinal);
    private string[] _columnOrder = OptionsPageState.DefaultOptionColumns.ToArray();
    private OptionRow[] _calls = [];
    private OptionRow[] _puts = [];
    private double? _centerStrike;
    private bool _showGreeks = true;
    private bool _compact;
    private double CurrentRowHeight => _compact ? CompactRowHeight : DefaultRowHeight;
    private readonly List<RowUi> _rows = [];
    private readonly Dictionary<string, bool> _selected = new(StringComparer.Ordinal);
    private int _atmRowIndex = -1;
    private double? _pendingCenterStrike;
    private bool _userScrolled;
    private double _topPadding;

    public OptionTQuoteControl(
        Action<string> openOption,
        Action<OptionRow, bool, bool, bool> toggleOption)
    {
        _openOption = openOption;
        _toggleOption = toggleOption;
        _headerHost.Content = BuildHeader();
        _body = new Grid
        {
            RowDefinitions = new RowDefinitions(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _scroll = new ScrollViewer
        {
            Content = _body,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _scroll.SizeChanged += (_, _) =>
        {
            UpdateCenterPadding();
            CenterOnAtmIfNeeded();
        };
        _scroll.LayoutUpdated += (_, _) => CenterOnAtmIfNeeded();
        _scroll.AddHandler(
            InputElement.PointerWheelChangedEvent,
            (_, _) => _userScrolled = true,
            RoutingStrategies.Tunnel);
        _scroll.PointerPressed += (_, args) =>
        {
            if (args.Source is Visual source
                && source.GetVisualAncestors().Prepend(source).OfType<ScrollBar>().Any())
            {
                _userScrolled = true;
            }
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("46,*"),
            Children = { _headerHost, _scroll },
        };
        Grid.SetRow(_scroll, 1);
        Content = root;
    }

    /// <summary>
    /// 重建期权链。centerStrike 为平值附近的行权价；构建完成后把该行滚动到
    /// 可视区域中央，保证平值始终位于 T 型报价中轴。
    /// </summary>
    public void SetChain(IReadOnlyList<OptionRow> calls, IReadOnlyList<OptionRow> puts, double? centerStrike = null)
    {
        _calls = calls.ToArray();
        _puts = puts.ToArray();
        _centerStrike = centerStrike;
        RenderChain();
    }

    /// <summary>显示/隐藏希腊值列；T 型报价结构、行权价与买卖勾选列保持不变。</summary>
    public void SetShowGreeks(bool show)
    {
        if (_showGreeks == show) return;
        _showGreeks = show;
        Rebuild();
    }

    /// <summary>应用列顺序（CALL 侧；PUT 自动镜像）、隐藏列与紧凑行高。</summary>
    public void SetColumns(
        IReadOnlyList<string>? order,
        IReadOnlyCollection<string>? hidden,
        bool compact)
    {
        var next = (order ?? [])
            .Where(OptionsPageState.DefaultOptionColumns.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var key in OptionsPageState.DefaultOptionColumns)
        {
            if (!next.Contains(key)) next.Add(key);
        }
        _columnOrder = next.ToArray();
        _hiddenColumns.Clear();
        foreach (var key in hidden ?? Array.Empty<string>())
        {
            if (OptionsPageState.DefaultOptionColumns.Contains(key)) _hiddenColumns.Add(key);
        }
        _compact = compact;
        Rebuild();
    }

    public bool ShowGreeks => _showGreeks;
    internal IReadOnlyList<string> ColumnOrder => _columnOrder;
    internal IReadOnlyCollection<string> HiddenColumns => _hiddenColumns;
    internal bool CompactRows => _compact;
    internal static string LabelFor(string key) => ColumnLabels.GetValueOrDefault(key, key);

    private void Rebuild()
    {
        _headerHost.Content = BuildHeader();
        if (_calls.Length > 0 || _puts.Length > 0) RenderChain();
    }

    private string KeyAt(bool isCall, int slot) =>
        isCall ? _columnOrder[slot] : _columnOrder[_columnOrder.Length - 1 - slot];

    private bool IsVisibleKey(string key) =>
        !_hiddenColumns.Contains(key) && (_showGreeks || !GreekColumns.Contains(key));

    private void RenderChain()
    {
        _rows.Clear();
        _body.Children.Clear();
        _body.RowDefinitions.Clear();
        var calls = _calls;
        var puts = _puts;
        var centerStrike = _centerStrike;
        var callByStrike = calls.ToDictionary(row => row.Strike);
        var putByStrike = puts.ToDictionary(row => row.Strike);
        var strikes = callByStrike.Keys.Concat(putByStrike.Keys)
            .Distinct()
            .OrderBy(value => value)
            .ToList();
        _atmRowIndex = -1;
        if (centerStrike is > 0 && strikes.Count > 0)
        {
            var nearest = strikes
                .Select((strike, index) => (strike, index))
                .OrderBy(item => Math.Abs(item.strike - centerStrike.Value))
                .First();
            _atmRowIndex = nearest.index;
        }
        for (var index = 0; index < strikes.Count; index++)
        {
            var strike = strikes[index];
            callByStrike.TryGetValue(strike, out var call);
            putByStrike.TryGetValue(strike, out var put);
            var row = BuildRow(call, put, strike, index);
            Grid.SetRow(row.Border, index);
            _body.RowDefinitions.Add(new RowDefinition(new GridLength(CurrentRowHeight)));
            _body.Children.Add(row.Border);
            _rows.Add(row);
        }
        _pendingCenterStrike = centerStrike;
        UpdateCenterPadding();
        CenterOnAtmIfNeeded();
    }

    /// <summary>平值行是否已滚到可视区域中央；供自检使用。</summary>
    internal bool? IsAtmCentered
    {
        get
        {
            if (_atmRowIndex < 0 || _scroll.Viewport.Height <= 0) return null;
            if (_scroll.Extent.Height <= _scroll.Viewport.Height + 1) return true;
            var rowCenter = _topPadding + _atmRowIndex * CurrentRowHeight + CurrentRowHeight / 2;
            var viewCenter = _scroll.Offset.Y + _scroll.Viewport.Height / 2;
            return Math.Abs(rowCenter - viewCenter) <= CurrentRowHeight;
        }
    }

    internal int AtmRowIndex => _atmRowIndex;
    internal double ScrollOffsetY => _scroll.Offset.Y;
    internal double ScrollViewportHeight => _scroll.Viewport.Height;
    internal double ScrollExtentHeight => _scroll.Extent.Height;

    /// <summary>
    /// 上下补半屏空白，使最顶部/最底部的行权价也能滚到视口中央。
    /// </summary>
    private void UpdateCenterPadding()
    {
        var viewport = _scroll.Viewport.Height;
        if (viewport <= 1) return;
        var padding = Math.Max(0, viewport / 2 - CurrentRowHeight / 2);
        if (Math.Abs(_topPadding - padding) < 0.5) return;
        _topPadding = padding;
        _body.Margin = new Thickness(0, padding, 0, padding);
    }

    private void CenterOnAtmIfNeeded()
    {
        if (_pendingCenterStrike is null || _atmRowIndex < 0 || _userScrolled) return;
        var viewport = _scroll.Viewport.Height;
        if (viewport <= 1) return;
        var maxOffset = Math.Max(0, _scroll.Extent.Height - viewport);
        if (maxOffset <= 0) return;
        var target = _topPadding + _atmRowIndex * CurrentRowHeight + CurrentRowHeight / 2 - viewport / 2;
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(target, 0, maxOffset));
    }

    public void SetSelected(IEnumerable<OptionLegSelection> selections)
    {
        _selected.Clear();
        foreach (var selection in selections) _selected[selection.InstrumentId] = selection.IsLong;
        foreach (var row in _rows)
        {
            ApplySelection(row.Call, row.CallBuy, row.CallSell);
            ApplySelection(row.Put, row.PutBuy, row.PutSell);
        }
    }

    private void ApplySelection(OptionRow? row, CheckBox? buy, CheckBox? sell)
    {
        if (row is null) return;
        var hasSelection = _selected.TryGetValue(row.InstrumentId, out var isLong);
        if (buy is not null) buy.IsChecked = hasSelection && isLong;
        if (sell is not null) sell.IsChecked = hasSelection && !isLong;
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

    private void UpdateSide(OptionRow? row, IReadOnlyList<TextBlock> cells, bool isCall)
    {
        if (row is null) return;
        for (var slot = 0; slot < cells.Count && slot < 9; slot++)
        {
            var key = KeyAt(isCall, slot);
            cells[slot].Text = Value(row, key);
            cells[slot].Foreground = key is "change" or "last"
                ? row.Tone
                : AppTheme.Text;
        }
    }

    private static string Value(OptionRow row, string key) => key switch
    {
        "vega" => row.Vega,
        "theta" => row.Theta,
        "gamma" => row.Gamma,
        "delta" => row.Delta,
        "oi" => row.OpenInterest,
        "volume" => row.Volume,
        "iv" => row.Iv,
        "change" => row.Change,
        _ => row.Last,
    };

    private RowUi BuildRow(OptionRow? call, OptionRow? put, double strike, int index)
    {
        var isAtm = index == _atmRowIndex;
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(',', BuildColumns())),
            Background = index % 2 == 0 ? Brushes.Transparent : AppTheme.PanelAlt,
        };
        var callCells = new List<TextBlock>();
        var putCells = new List<TextBlock>();
        for (var slot = 0; slot < 9; slot++)
        {
            var cell = Cell(call, slot, isCall: true, isAtm);
            cell.IsVisible = IsVisibleKey(KeyAt(true, slot));
            callCells.Add(cell);
            grid.Children.Add(cell);
            Grid.SetColumn(cell, slot);
        }
        var callSelection = call is null ? default : BuildSelectionPair(call, isCall: true);
        if (callSelection.Buy is not null)
        {
            grid.Children.Add(callSelection.Buy);
            Grid.SetColumn(callSelection.Buy, 9);
        }
        if (callSelection.Sell is not null)
        {
            grid.Children.Add(callSelection.Sell);
            Grid.SetColumn(callSelection.Sell, 10);
        }
        var strikeCell = new TextBlock
        {
            Text = strike.ToString("0.###"),
            FontFamily = AppTheme.UiFontFamily,
            FontSize = UiTokens.Fonts.Subtitle,
            FontWeight = isAtm ? FontWeight.Bold : FontWeight.SemiBold,
            Foreground = AppTheme.Gold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = AppTheme.HeaderActive,
        };
        grid.Children.Add(strikeCell);
        Grid.SetColumn(strikeCell, 11);
        var putSelection = put is null ? default : BuildSelectionPair(put, isCall: false);
        if (putSelection.Buy is not null)
        {
            grid.Children.Add(putSelection.Buy);
            Grid.SetColumn(putSelection.Buy, 12);
        }
        if (putSelection.Sell is not null)
        {
            grid.Children.Add(putSelection.Sell);
            Grid.SetColumn(putSelection.Sell, 13);
        }
        for (var slot = 0; slot < 9; slot++)
        {
            var cell = Cell(put, slot, isCall: false, isAtm);
            cell.IsVisible = IsVisibleKey(KeyAt(false, slot));
            putCells.Add(cell);
            grid.Children.Add(cell);
            Grid.SetColumn(cell, 14 + slot);
        }
        var border = new Border
        {
            Child = grid,
            Height = CurrentRowHeight,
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
            var centerWidth = 4 * CheckColumnWidth + StrikeColumnWidth;
            var wingWidth = Math.Max(0, (grid.Bounds.Width - centerWidth) / 2);
            var rowOption = x < wingWidth ? call : x > wingWidth + centerWidth ? put : null;
            if (rowOption is null) return;
            _openOption(rowOption.InstrumentId);
            args.Handled = true;
        };
        return new RowUi(
            border,
            call,
            put,
            callCells,
            putCells,
            callSelection.Buy,
            callSelection.Sell,
            putSelection.Buy,
            putSelection.Sell);
    }

    private SelectionPair BuildSelectionPair(OptionRow row, bool isCall)
    {
        var buy = SelectionCheck(row, isCall, isLong: true);
        var sell = SelectionCheck(row, isCall, isLong: false);
        buy.Click += (_, _) => OnSelectionClicked(row, isCall, isLong: true, buy, sell);
        sell.Click += (_, _) => OnSelectionClicked(row, isCall, isLong: false, sell, buy);
        return new SelectionPair(buy, sell);
    }

    private CheckBox SelectionCheck(OptionRow row, bool isCall, bool isLong)
    {
        var isSelected = _selected.TryGetValue(row.InstrumentId, out var selectedLong)
                         && selectedLong == isLong;
        var check = new CheckBox
        {
            IsChecked = isSelected,
            MinWidth = 20,
            MinHeight = 20,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(
            check,
            $"{(isLong ? "买入" : "卖出")} {(isCall ? "CALL" : "PUT")} 加入收益曲线");
        return check;
    }

    private void OnSelectionClicked(
        OptionRow row,
        bool isCall,
        bool isLong,
        CheckBox current,
        CheckBox sibling)
    {
        var selected = current.IsChecked == true;
        if (selected) sibling.IsChecked = false;
        if (selected) _selected[row.InstrumentId] = isLong;
        else _selected.Remove(row.InstrumentId);
        _toggleOption(row, isCall, isLong, selected);
    }

    private TextBlock Cell(OptionRow? row, int slot, bool isCall, bool isAtm)
    {
        // 行数据由 UpdateSide 写入；这里只创建可复用控件。
        var key = KeyAt(isCall, slot);
        return new TextBlock
        {
            Text = row is null ? "--" : Value(row, key),
            FontFamily = AppTheme.UiFontFamily,
            FontSize = _compact ? UiTokens.Fonts.Caption : UiTokens.Fonts.Body,
            FontWeight = isAtm ? FontWeight.Bold : FontWeight.Normal,
            Foreground = key is "change" or "last"
                ? row?.Tone ?? AppTheme.Muted
                : AppTheme.Text,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(_compact ? 2 : 4, 0, _compact ? 2 : 4, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
    }

    private string[] BuildColumns()
    {
        var columns = new string[23];
        for (var slot = 0; slot < 9; slot++)
        {
            columns[slot] = IsVisibleKey(KeyAt(true, slot)) ? "*" : "0";
        }
        columns[9] = "32";
        columns[10] = "32";
        columns[11] = "76";
        columns[12] = "32";
        columns[13] = "32";
        for (var slot = 0; slot < 9; slot++)
        {
            columns[14 + slot] = IsVisibleKey(KeyAt(false, slot)) ? "*" : "0";
        }
        return columns;
    }

    private Control BuildHeader()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(',', BuildColumns())),
            RowDefinitions = new RowDefinitions("22,28"),
            Background = AppTheme.Header,
        };
        var callGroup = HeaderLabel("CALL 认购", AppTheme.Up);
        callGroup.HorizontalAlignment = HorizontalAlignment.Left;
        callGroup.FontWeight = FontWeight.Bold;
        grid.Children.Add(callGroup);
        Grid.SetColumnSpan(callGroup, 9);
        AddSelectionHeader(grid, "买", 9, AppTheme.Up);
        AddSelectionHeader(grid, "卖", 10, AppTheme.Down);
        var strikeGroup = HeaderLabel("行权价", AppTheme.Gold);
        strikeGroup.HorizontalAlignment = HorizontalAlignment.Center;
        strikeGroup.FontWeight = FontWeight.Bold;
        grid.Children.Add(strikeGroup);
        Grid.SetColumn(strikeGroup, 11);
        AddSelectionHeader(grid, "买", 12, AppTheme.Up);
        AddSelectionHeader(grid, "卖", 13, AppTheme.Down);
        var putGroup = HeaderLabel("PUT 认沽", AppTheme.Down);
        putGroup.HorizontalAlignment = HorizontalAlignment.Right;
        putGroup.FontWeight = FontWeight.Bold;
        grid.Children.Add(putGroup);
        Grid.SetColumn(putGroup, 14);
        Grid.SetColumnSpan(putGroup, 9);
        for (var slot = 0; slot < 9; slot++)
        {
            var key = KeyAt(true, slot);
            var label = HeaderLabel(ColumnLabels[key], AppTheme.Up);
            label.IsVisible = IsVisibleKey(key);
            Grid.SetRow(label, 1);
            grid.Children.Add(label);
            Grid.SetColumn(label, slot);
        }
        var strike = HeaderLabel("", AppTheme.Gold);
        Grid.SetRow(strike, 1);
        grid.Children.Add(strike);
        Grid.SetColumn(strike, 11);
        for (var slot = 0; slot < 9; slot++)
        {
            var key = KeyAt(false, slot);
            var label = HeaderLabel(ColumnLabels[key], AppTheme.Down);
            label.IsVisible = IsVisibleKey(key);
            Grid.SetRow(label, 1);
            grid.Children.Add(label);
            Grid.SetColumn(label, 14 + slot);
        }
        return grid;
    }

    private static void AddSelectionHeader(Grid grid, string text, int column, IBrush foreground)
    {
        var label = HeaderLabel(text, foreground);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.Margin = new Thickness(0);
        grid.Children.Add(label);
        Grid.SetColumn(label, column);
    }

    private static TextBlock HeaderLabel(string text, IBrush foreground) => new()
    {
        Text = text,
        FontSize = UiTokens.Fonts.Label,
        FontWeight = FontWeight.SemiBold,
        Foreground = foreground,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0, 4, 0),
    };

    private readonly record struct SelectionPair(CheckBox? Buy, CheckBox? Sell);

    private sealed record RowUi(
        Border Border,
        OptionRow? Call,
        OptionRow? Put,
        IReadOnlyList<TextBlock> CallCells,
        IReadOnlyList<TextBlock> PutCells,
        CheckBox? CallBuy,
        CheckBox? CallSell,
        CheckBox? PutBuy,
        CheckBox? PutSell);
}
