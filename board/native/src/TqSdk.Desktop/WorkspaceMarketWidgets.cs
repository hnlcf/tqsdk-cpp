using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

internal static class WorkspaceText
{
    public static readonly IBrush Text = Brush.Parse("#d8e1ea");
    public static readonly IBrush Muted = Brush.Parse("#7b8794");
    public static readonly IBrush Up = Brush.Parse("#f6465d");
    public static readonly IBrush Down = Brush.Parse("#0ecb81");
    public static readonly IBrush Accent = Brush.Parse("#4f8cff");

    public static string Price(double? value, int decimals) =>
        value is > 0 ? value.Value.ToString("F" + Math.Clamp(decimals, 0, 4)) : "--";

    public static string Volume(long? value) =>
        value is > 0 ? value.Value.ToString("N0") : "--";

    public static string Money(double? value) =>
        value is null || double.IsNaN(value.Value) || double.IsInfinity(value.Value)
            ? "--"
            : value.Value.ToString("N2");

    public static TextBlock Label(string text, double size = 11) => new()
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
        _symbol = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 12, Foreground = WorkspaceText.Accent };
        _last = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 22, FontWeight = FontWeight.Bold, Foreground = WorkspaceText.Text };
        _change = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 12, Foreground = WorkspaceText.Text };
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
        var tone = change is >= 0 ? WorkspaceText.Up : WorkspaceText.Down;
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
        Set(_upper, WorkspaceText.Price(quote.UpperLimit, decimals));
        Set(_lower, WorkspaceText.Price(quote.LowerLimit, decimals));
    }

    private static TextBlock Cell(string label) => new()
    {
        Text = label + "  --",
        FontFamily = new FontFamily("monospace"),
        FontSize = 11,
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
    private readonly Action<double, string> _onPrice;
    private readonly List<(Button Button, TextBlock Price, TextBlock Volume, bool IsAsk, int Level)> _rows = [];
    private QuoteSnapshot? _quote;

    public WorkspaceOrderBookWidget(Action<double, string> onPrice)
    {
        _onPrice = onPrice;
        var panel = new StackPanel { Margin = new Thickness(4, 2, 4, 4) };
        var head = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("48,*,*"),
            Margin = new Thickness(6, 2),
            Children =
            {
                WorkspaceText.Label("档位"),
                WorkspaceText.Label("价格"),
                WorkspaceText.Label("手数"),
            },
        };
        Grid.SetColumn(head.Children[1], 1);
        Grid.SetColumn(head.Children[2], 2);
        panel.Children.Add(head);
        for (var level = 5; level >= 1; level--)
        {
            panel.Children.Add(CreateRow(level, true));
        }
        for (var level = 1; level <= 5; level++)
        {
            panel.Children.Add(CreateRow(level, false));
        }
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = panel,
        };
    }

    public void Update(QuoteSnapshot? quote)
    {
        _quote = quote;
        var decimals = quote?.PriceDecs ?? 1;
        foreach (var row in _rows)
        {
            var level = row.Level;
            var price = row.IsAsk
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
            var volume = row.IsAsk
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
            row.Price.Text = WorkspaceText.Price(price, decimals);
            row.Volume.Text = WorkspaceText.Volume(volume);
            row.Price.Foreground = row.IsAsk ? WorkspaceText.Down : WorkspaceText.Up;
            row.Button.Tag = price;
            row.Button.IsEnabled = price is > 0;
        }
    }

    private Button CreateRow(int level, bool isAsk)
    {
        var label = new TextBlock
        {
            Text = (isAsk ? "卖" : "买") + level,
            FontSize = 11,
            Foreground = isAsk ? WorkspaceText.Down : WorkspaceText.Up,
        };
        var price = new TextBlock
        {
            FontFamily = new FontFamily("monospace"),
            FontSize = 11,
            Foreground = isAsk ? WorkspaceText.Down : WorkspaceText.Up,
        };
        var volume = new TextBlock
        {
            FontFamily = new FontFamily("monospace"),
            FontSize = 11,
            Foreground = WorkspaceText.Muted,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("42,88,64"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { label, price, volume },
        };
        Grid.SetColumn(price, 1);
        Grid.SetColumn(volume, 2);
        var button = new Button
        {
            Content = grid,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 0),
            Height = 21,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        button.Click += (_, _) =>
        {
            if (button.Tag is double value && value > 0)
            {
                _onPrice(value, isAsk ? "BUY" : "SELL");
            }
        };
        _rows.Add((button, price, volume, isAsk, level));
        return button;
    }
}

internal sealed record TapeRow(string Time, double Price, long Volume, bool IsBuy);

internal sealed class WorkspaceTapeWidget : UserControl
{
    private readonly ObservableCollection<TapeRow> _rows = [];
    private readonly ListBox _list;
    private string? _symbol;
    private long? _lastVolume;
    private double? _lastPrice;

    public WorkspaceTapeWidget()
    {
        _list = new ListBox
        {
            ItemsSource = _rows,
            Background = Brushes.Transparent,
            FontSize = 11,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<TapeRow>((row, _) =>
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("72,*,Auto"),
                    Children =
                    {
                        new TextBlock { Text = row.Time, Foreground = WorkspaceText.Muted, FontFamily = new FontFamily("monospace") },
                        new TextBlock
                        {
                            Text = row.Price.ToString("F2"),
                            Foreground = row.IsBuy ? WorkspaceText.Up : WorkspaceText.Down,
                            FontFamily = new FontFamily("monospace"),
                            [Grid.ColumnProperty] = 1,
                        },
                        new TextBlock
                        {
                            Text = row.Volume.ToString("N0"),
                            Foreground = WorkspaceText.Muted,
                            FontFamily = new FontFamily("monospace"),
                            [Grid.ColumnProperty] = 2,
                        },
                    },
                }, supportsRecycling: true),
        };
        Content = _list;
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
        }
        var volume = quote.Volume;
        var price = quote.LastPrice;
        if (volume is null || price is null || price <= 0) return;
        if (_lastVolume is { } previous && volume > previous)
        {
            var side = _lastPrice is null || price >= _lastPrice;
            _rows.Insert(0, new TapeRow(
                DateTime.Now.ToString("HH:mm:ss"),
                price.Value,
                volume.Value - previous,
                side));
            while (_rows.Count > 80) _rows.RemoveAt(_rows.Count - 1);
        }
        _lastVolume = volume;
        _lastPrice = price;
    }
}
