using System.Collections.ObjectModel;
using TqSdk.Ui;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

internal static class WorkspaceText
{
    public static IBrush Text => AppTheme.Text;
    public static IBrush Muted => AppTheme.Muted;
    public static IBrush Up => AppTheme.Up;
    public static IBrush Down => AppTheme.Down;
    public static IBrush Accent => AppTheme.Accent;

    public static string Price(double? value, int decimals) =>
        value is > 0 ? value.Value.ToString("F" + Math.Clamp(decimals, 0, 4)) : "--";

    public static string Volume(long? value) =>
        value is > 0 ? value.Value.ToString("N0") : "--";

    public static string Money(double? value) =>
        value is null || double.IsNaN(value.Value) || double.IsInfinity(value.Value)
            ? "--"
            : value.Value.ToString("N2");

    public static TextBlock Label(string text, double size = UiTokens.Fonts.Label) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Muted,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
}

internal sealed class WorkspaceQuoteWidget : UserControl
{
    private readonly TextBlock _symbol;
    private readonly TextBlock _last;
    private readonly TextBlock _change;
    private readonly TextBlock _open;
    private readonly TextBlock _high;
    private readonly TextBlock _low;
    private readonly TextBlock _previous;
    private readonly TextBlock _volume;
    private readonly TextBlock _openInterest;
    private readonly TextBlock _bid1;
    private readonly TextBlock _ask1;
    private readonly TextBlock _upper;
    private readonly TextBlock _lower;

    public WorkspaceQuoteWidget()
    {
        _symbol = new TextBlock { FontFamily = AppTheme.UiFontFamily, FontSize = UiTokens.Fonts.Body, Foreground = WorkspaceText.Accent };
        _last = new TextBlock { FontFamily = AppTheme.UiFontFamily, FontSize = UiTokens.Fonts.Price, FontWeight = FontWeight.Bold, Foreground = WorkspaceText.Text };
        _change = new TextBlock { FontFamily = AppTheme.UiFontFamily, FontSize = UiTokens.Fonts.Body, Foreground = WorkspaceText.Text };
        _open = Cell("今开");
        _high = Cell("最高");
        _low = Cell("最低");
        _previous = Cell("昨结");
        _volume = Cell("成交量");
        _openInterest = Cell("持仓量");
        _bid1 = Cell("买一");
        _ask1 = Cell("卖一");
        _upper = Cell("涨停");
        _lower = Cell("跌停");

        var hero = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(10, 8, 10, 6),
            Children = { _symbol, _last, _change },
        };
        Grid.SetColumn(_last, 1);
        Grid.SetColumn(_change, 2);
        _last.HorizontalAlignment = HorizontalAlignment.Center;

        var grid = new Grid
        {
            Margin = new Thickness(8, 0, 8, 8),
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto"),
        };
        Add(grid, _open, 0, 0);
        Add(grid, _high, 0, 1);
        Add(grid, _low, 1, 0);
        Add(grid, _previous, 1, 1);
        Add(grid, _volume, 2, 0);
        Add(grid, _openInterest, 2, 1);
        Add(grid, _bid1, 3, 0);
        Add(grid, _ask1, 3, 1);
        Add(grid, _upper, 4, 0);
        Add(grid, _lower, 4, 1);
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel { Children = { hero, grid } },
        };
    }

    public void Update(QuoteSnapshot? quote)
    {
        if (quote is null)
        {
            _symbol.Text = "--";
            _last.Text = "--";
            _change.Text = "";
            return;
        }
        var decimals = quote.PriceDecs ?? 1;
        var previous = quote.PreSettlement ?? quote.PreClose;
        var change = previous is > 0 && quote.LastPrice is { } last
            ? last - previous.Value
            : (double?)null;
        var pct = change is null || previous is not > 0 ? (double?)null : change / previous * 100;
        _symbol.Text = quote.InstrumentName ?? quote.Symbol;
        _last.Text = WorkspaceText.Price(quote.LastPrice, decimals);
        _change.Text = change is null
            ? ""
            : $"{change:+0.00;-0.00;0.00}  {pct:+0.00;-0.00;0.00}%";
        var tone = change switch
        {
            > 0 => WorkspaceText.Up,
            < 0 => WorkspaceText.Down,
            _ => WorkspaceText.Muted,
        };
        _last.Foreground = tone;
        _change.Foreground = tone;
        Set(_open, WorkspaceText.Price(quote.Open, decimals));
        Set(_high, WorkspaceText.Price(quote.High, decimals));
        Set(_low, WorkspaceText.Price(quote.Low, decimals));
        Set(_previous, WorkspaceText.Price(previous, decimals));
        Set(_volume, WorkspaceText.Volume(quote.Volume));
        Set(_openInterest, quote.OpenInterest is > 0 ? quote.OpenInterest.Value.ToString("N0") : "--");
        Set(_bid1, WorkspaceText.Price(quote.BidPrice1, decimals));
        Set(_ask1, WorkspaceText.Price(quote.AskPrice1, decimals));
        _bid1.Foreground = WorkspaceText.Up;
        _ask1.Foreground = WorkspaceText.Down;
        Set(_upper, WorkspaceText.Price(quote.UpperLimit, decimals));
        Set(_lower, WorkspaceText.Price(quote.LowerLimit, decimals));
    }

    private static TextBlock Cell(string label) => new()
    {
        Text = label + "  --",
        FontFamily = AppTheme.UiFontFamily,
        FontSize = UiTokens.Fonts.Label,
        Foreground = WorkspaceText.Muted,
        Margin = new Thickness(4, 2),
    };

    private static void Set(TextBlock block, string value)
    {
        var label = block.Text?.Split("  ")[0] ?? "";
        block.Text = label + "  " + value;
    }

    private static void Add(Grid grid, Control child, int row, int column)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }
}

internal sealed class WorkspaceOrderBookWidget : UserControl
{
    private static IBrush AskBarBrush => AppTheme.DownFaint;
    private static IBrush BidBarBrush => AppTheme.UpFaint;
    private readonly Action<double, string> _onPrice;
    private readonly StackPanel _panel;
    private readonly Grid _header;
    private readonly List<(Button Button, TextBlock Price, TextBlock Volume, Border Bar, bool IsAsk, int Level, Grid Grid)> _rows = [];
    private readonly TextBlock _spread;
    private readonly double[] _widths;

    public WorkspaceOrderBookWidget(Action<double, string> onPrice)
    {
        _onPrice = onPrice;
        _widths = MarketColumnStore.Shared.Load("order-book", [48, 110, 72]);
        _panel = new StackPanel { Margin = new Thickness(4, 2, 4, 4) };
        _header = CreateHeader();
        _panel.Children.Add(_header);
        for (var level = 5; level >= 1; level--)
        {
            _panel.Children.Add(CreateRow(level, true));
        }
        _spread = new TextBlock
        {
            Text = "价差  --",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = WorkspaceText.Muted,
            FontFamily = AppTheme.UiFontFamily,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2),
        };
        _panel.Children.Add(new Border
        {
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 1),
            Padding = new Thickness(0, 1),
            Child = _spread,
        });
        for (var level = 1; level <= 5; level++)
        {
            _panel.Children.Add(CreateRow(level, false));
        }
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _panel,
        };
    }

    public void Update(QuoteSnapshot? quote)
    {
        var decimals = Math.Clamp(quote?.PriceDecs ?? 1, 0, 4);
        var maxVolume = 0L;
        foreach (var row in _rows)
        {
            var volume = VolumeAt(quote, row.IsAsk, row.Level);
            if (volume is > 0) maxVolume = Math.Max(maxVolume, volume.Value);
        }
        foreach (var row in _rows)
        {
            var price = PriceAt(quote, row.IsAsk, row.Level);
            var volume = VolumeAt(quote, row.IsAsk, row.Level);
            row.Price.Text = WorkspaceText.Price(price, decimals);
            row.Volume.Text = WorkspaceText.Volume(volume);
            row.Price.Foreground = row.IsAsk ? WorkspaceText.Down : WorkspaceText.Up;
            row.Price.FontWeight = row.Level == 1 ? FontWeight.SemiBold : FontWeight.Normal;
            row.Button.Tag = price;
            row.Button.IsEnabled = price is > 0;
            var ratio = maxVolume > 0 && volume is > 0 ? (double)volume.Value / maxVolume : 0;
            row.Bar.Width = ratio > 0 ? 6 + Math.Max(0, _widths[2] - 14) * ratio : 0;
            row.Bar.IsVisible = ratio > 0;
            row.Bar.Background = row.IsAsk ? AskBarBrush : BidBarBrush;
        }
        var bid = quote?.BidPrice1;
        var ask = quote?.AskPrice1;
        _spread.Text = bid is > 0 && ask is > 0
            ? $"价差  {(ask.Value - bid.Value).ToString("F" + decimals)}    {(ask.Value - bid.Value) / ask.Value * 100:F2}%"
            : "价差  --";
    }

    private ColumnDefinitions ContentColumns() =>
        new($"{_widths[0]},{_widths[1]},{_widths[2]}");

    private ColumnDefinitions HeaderColumns() =>
        new($"{_widths[0]},4,{_widths[1]},4,{_widths[2]}");

    private Grid CreateHeader()
    {
        var header = new Grid
        {
            ColumnDefinitions = HeaderColumns(),
            Height = 22,
            Margin = new Thickness(8, 0),
        };
        header.Children.Add(HeaderLabel("档位", 0));
        header.Children.Add(HeaderLabel("价格", 2));
        header.Children.Add(HeaderLabel("手数", 4));
        AddHeaderSplitter(header, 1);
        AddHeaderSplitter(header, 3);
        return header;
    }

    private static TextBlock HeaderLabel(string text, int column)
    {
        var label = WorkspaceText.Label(text, UiTokens.Fonts.Caption);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.TextAlignment = TextAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, column);
        return label;
    }

    private void AddHeaderSplitter(Grid header, int column)
    {
        var splitter = new GridSplitter
        {
            Width = 4,
            Background = Brushes.Transparent,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ToolTip.SetTip(splitter, "拖动调整列宽");
        splitter.DragCompleted += (_, _) => CommitHeaderWidths(header);
        splitter.PointerReleased += (_, _) => CommitHeaderWidths(header);
        Grid.SetColumn(splitter, column);
        header.Children.Add(splitter);
    }

    private void CommitHeaderWidths(Grid header)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (header.ColumnDefinitions.Count < 5) return;
            var widths = new[]
            {
                header.ColumnDefinitions[0].Width.Value,
                header.ColumnDefinitions[2].Width.Value,
                header.ColumnDefinitions[4].Width.Value,
            };
            if (widths.Any(value => !double.IsFinite(value) || value < 12)) return;
            _widths[0] = widths[0];
            _widths[1] = widths[1];
            _widths[2] = widths[2];
            MarketColumnStore.Shared.Save("order-book", _widths);
            foreach (var row in _rows)
            {
                row.Grid.ColumnDefinitions = ContentColumns();
            }
        });
    }

    private static double? PriceAt(QuoteSnapshot? quote, bool isAsk, int level) => isAsk
        ? level switch
        {
            1 => quote?.AskPrice1,
            2 => quote?.AskPrice2,
            3 => quote?.AskPrice3,
            4 => quote?.AskPrice4,
            _ => quote?.AskPrice5,
        }
        : level switch
        {
            1 => quote?.BidPrice1,
            2 => quote?.BidPrice2,
            3 => quote?.BidPrice3,
            4 => quote?.BidPrice4,
            _ => quote?.BidPrice5,
        };

    private static long? VolumeAt(QuoteSnapshot? quote, bool isAsk, int level) => isAsk
        ? level switch
        {
            1 => quote?.AskVolume1,
            2 => quote?.AskVolume2,
            3 => quote?.AskVolume3,
            4 => quote?.AskVolume4,
            _ => quote?.AskVolume5,
        }
        : level switch
        {
            1 => quote?.BidVolume1,
            2 => quote?.BidVolume2,
            3 => quote?.BidVolume3,
            4 => quote?.BidVolume4,
            _ => quote?.BidVolume5,
        };

    private Button CreateRow(int level, bool isAsk)
    {
        var label = new TextBlock
        {
            Text = (isAsk ? "卖" : "买") + level,
            FontSize = UiTokens.Fonts.Caption,
            Foreground = isAsk ? WorkspaceText.Down : WorkspaceText.Up,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var price = new TextBlock
        {
            FontFamily = AppTheme.UiFontFamily,
            FontSize = UiTokens.Fonts.Caption,
            Foreground = isAsk ? WorkspaceText.Down : WorkspaceText.Up,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var volume = new TextBlock
        {
            FontFamily = AppTheme.UiFontFamily,
            FontSize = UiTokens.Fonts.Caption,
            Foreground = WorkspaceText.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var bar = new Border
        {
            Height = 13,
            Width = 0,
            IsVisible = false,
            CornerRadius = new CornerRadius(2),
            Background = isAsk ? AskBarBrush : BidBarBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
        };
        var grid = new Grid
        {
            ColumnDefinitions = ContentColumns(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { label, bar, price, volume },
        };
        Grid.SetColumn(bar, 2);
        Grid.SetColumn(price, 1);
        Grid.SetColumn(volume, 2);
        var button = new Button
        {
            Content = grid,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 0),
            Height = 22,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        button.Click += (_, _) =>
        {
            if (button.Tag is double value && value > 0)
            {
                _onPrice(value, isAsk ? "BUY" : "SELL");
            }
        };
        _rows.Add((button, price, volume, bar, isAsk, level, grid));
        return button;
    }
}

internal sealed record TapeRow(string Time, double Price, long Volume, bool IsBuy, bool IsLarge);

internal sealed class WorkspaceTapeWidget : UserControl
{
    private readonly ObservableCollection<TapeRow> _rows = [];
    private readonly ItemsControl _list;
    private readonly TextBlock _empty;
    private readonly Grid _header;
    private readonly double[] _widths;
    private string? _symbol;
    private long? _lastVolume;
    private double? _lastPrice;

    public WorkspaceTapeWidget()
    {
        _widths = MarketColumnStore.Shared.Load("tape", [72, 110, 72]);
        _header = CreateHeader();
        _list = new ItemsControl
        {
            ItemsSource = _rows,
            Margin = new Thickness(0),
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<TapeRow>((row, _) =>
                new Grid
                {
                    ColumnDefinitions = ContentColumns(),
                    Height = 18,
                    MinHeight = 18,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = row.Time,
                            Foreground = WorkspaceText.Muted,
                            FontFamily = AppTheme.UiFontFamily,
                            FontSize = UiTokens.Fonts.Caption,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextAlignment = TextAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = row.Price.ToString("F2"),
                            Foreground = row.IsBuy ? WorkspaceText.Up : WorkspaceText.Down,
                            FontFamily = AppTheme.UiFontFamily,
                            FontSize = UiTokens.Fonts.Caption,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextAlignment = TextAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            [Grid.ColumnProperty] = 1,
                        },
                        new TextBlock
                        {
                            Text = row.Volume.ToString("N0"),
                            Foreground = row.IsLarge ? WorkspaceText.Text : WorkspaceText.Muted,
                            FontWeight = row.IsLarge ? FontWeight.Bold : FontWeight.Normal,
                            FontFamily = AppTheme.UiFontFamily,
                            FontSize = UiTokens.Fonts.Caption,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextAlignment = TextAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            [Grid.ColumnProperty] = 2,
                        },
                    },
                }, supportsRecycling: true),
        };
        _empty = new TextBlock
        {
            Text = "等待成交",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = WorkspaceText.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var body = new Grid();
        body.Children.Add(_list);
        body.Children.Add(_empty);
        var separator = new Border { Height = 1, Background = AppTheme.Border };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { _header, separator, body },
        };
        Grid.SetRow(separator, 1);
        Grid.SetRow(body, 2);
        Content = root;
    }

    public void Update(QuoteSnapshot? quote)
    {
        if (quote is null) return;
        if (_symbol != quote.Symbol)
        {
            _symbol = quote.Symbol;
            _lastVolume = null;
            _lastPrice = null;
            _rows.Clear();
            _empty.IsVisible = true;
        }
        var volume = quote.Volume;
        var price = quote.LastPrice;
        if (volume is null || price is null || price <= 0) return;
        if (_lastVolume is { } previous && volume > previous)
        {
            var delta = volume.Value - previous;
            var side = _lastPrice is null || price >= _lastPrice;
            var average = _rows.Count == 0 ? 0 : _rows.Take(20).Average(row => row.Volume);
            var large = delta >= Math.Max(30, average * 2);
            var time = quote.DateTime is { Length: >= 19 } stamp
                ? stamp.Substring(11, 8)
                : DateTime.Now.ToString("HH:mm:ss");
            _rows.Insert(0, new TapeRow(time, price.Value, delta, side, large));
            while (_rows.Count > 80) _rows.RemoveAt(_rows.Count - 1);
            _empty.IsVisible = false;
        }
        _lastVolume = volume;
        _lastPrice = price;
    }

    private ColumnDefinitions ContentColumns() =>
        new($"{_widths[0]},{_widths[1]},{_widths[2]}");

    private ColumnDefinitions HeaderColumns() =>
        new($"{_widths[0]},4,{_widths[1]},4,{_widths[2]}");

    private Grid CreateHeader()
    {
        var header = new Grid
        {
            ColumnDefinitions = HeaderColumns(),
            Height = 22,
            Margin = new Thickness(0, 1, 0, 1),
        };
        header.Children.Add(HeaderLabel("时间", 0));
        header.Children.Add(HeaderLabel("价格", 2));
        header.Children.Add(HeaderLabel("手数", 4));
        AddHeaderSplitter(header, 1);
        AddHeaderSplitter(header, 3);
        return header;
    }

    private static TextBlock HeaderLabel(string text, int column)
    {
        var label = WorkspaceText.Label(text, UiTokens.Fonts.Caption);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.TextAlignment = TextAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, column);
        return label;
    }

    private void AddHeaderSplitter(Grid header, int column)
    {
        var splitter = new GridSplitter
        {
            Width = 4,
            Background = Brushes.Transparent,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ToolTip.SetTip(splitter, "拖动调整列宽");
        splitter.DragCompleted += (_, _) => CommitHeaderWidths(header);
        splitter.PointerReleased += (_, _) => CommitHeaderWidths(header);
        Grid.SetColumn(splitter, column);
        header.Children.Add(splitter);
    }

    private void CommitHeaderWidths(Grid header)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (header.ColumnDefinitions.Count < 5) return;
            var widths = new[]
            {
                header.ColumnDefinitions[0].Width.Value,
                header.ColumnDefinitions[2].Width.Value,
                header.ColumnDefinitions[4].Width.Value,
            };
            if (widths.Any(value => !double.IsFinite(value) || value < 12)) return;
            _widths[0] = widths[0];
            _widths[1] = widths[1];
            _widths[2] = widths[2];
            MarketColumnStore.Shared.Save("tape", _widths);
            // 模板行使用共享宽度；重建 ItemsSource 让可见行立即采用新列宽。
            _list.ItemsSource = null;
            _list.ItemsSource = _rows;
        });
    }
}
