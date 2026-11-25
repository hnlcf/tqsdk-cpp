using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Catalog;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

internal sealed class WatchRow : INotifyPropertyChanged
{
    private string _last = "--";
    private string _change = "";
    private IBrush _tone = WorkspaceText.Muted;

    public WatchRow(string symbol, string name)
    {
        Symbol = symbol;
        Name = name;
    }

    public string Symbol { get; }
    public string Name { get; }
    public string Last
    {
        get => _last;
        private set => Set(ref _last, value);
    }
    public string Change
    {
        get => _change;
        private set => Set(ref _change, value);
    }
    public IBrush Tone
    {
        get => _tone;
        private set => Set(ref _tone, value);
    }

    public void Update(QuoteSnapshot? quote)
    {
        if (quote?.LastPrice is not > 0)
        {
            Last = "--";
            Change = "";
            Tone = WorkspaceText.Muted;
            return;
        }
        var decimals = Math.Clamp(quote.PriceDecs ?? 1, 0, 4);
        Last = quote.LastPrice.Value.ToString("F" + decimals);
        var previous = quote.PreSettlement ?? quote.PreClose;
        if (previous is > 0)
        {
            var delta = quote.LastPrice.Value - previous.Value;
            var pct = delta / previous.Value * 100;
            Change = $"{pct:+0.00;-0.00;0.00}%";
            Tone = delta >= 0 ? WorkspaceText.Up : WorkspaceText.Down;
        }
        else
        {
            Change = "";
            Tone = WorkspaceText.Text;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal sealed class WorkspaceWatchlistWidget : UserControl
{
    private readonly WorkspaceContext _context;
    private readonly ObservableCollection<WatchRow> _rows = [];
    private readonly ListBox _list;
    private readonly TextBox _entry;

    public WorkspaceWatchlistWidget(WorkspaceContext context)
    {
        _context = context;
        _entry = new TextBox
        {
            PlaceholderText = "代码，例如 rb2701",
            FontSize = 11,
            Height = 26,
            FontFamily = new FontFamily("monospace"),
        };
        var add = new Button { Content = "加入", Height = 26, Padding = new Thickness(8, 0) };
        var remove = new Button { Content = "移除", Height = 26, Padding = new Thickness(8, 0) };
        add.Click += (_, _) => _ = AddSymbolAsync();
        remove.Click += (_, _) => RemoveSelected();
        var addRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,5,44,5,44"),
            Margin = new Thickness(6, 5, 6, 4),
            Children = { _entry, add, remove },
        };
        Grid.SetColumn(add, 2);
        Grid.SetColumn(remove, 4);

        _list = new ListBox
        {
            ItemsSource = _rows,
            Background = Brushes.Transparent,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<WatchRow>((row, _) =>
            {
                var symbol = new TextBlock
                {
                    Text = row.Symbol,
                    FontFamily = new FontFamily("monospace"),
                    FontSize = 11,
                    Foreground = WorkspaceText.Text,
                };
                var name = new TextBlock
                {
                    Text = row.Name,
                    FontSize = 10,
                    Foreground = WorkspaceText.Muted,
                    Margin = new Thickness(4, 0, 0, 0),
                };
                var last = new TextBlock
                {
                    Text = row.Last,
                    FontFamily = new FontFamily("monospace"),
                    FontSize = 11,
                    Foreground = row.Tone,
                    HorizontalAlignment = HorizontalAlignment.Right,
                };
                last.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(WatchRow.Last)));
                last.Bind(TextBlock.ForegroundProperty, new Avalonia.Data.Binding(nameof(WatchRow.Tone)));
                var change = new TextBlock
                {
                    Text = row.Change,
                    FontFamily = new FontFamily("monospace"),
                    FontSize = 10,
                    Foreground = row.Tone,
                    HorizontalAlignment = HorizontalAlignment.Right,
                };
                change.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(WatchRow.Change)));
                change.Bind(TextBlock.ForegroundProperty, new Avalonia.Data.Binding(nameof(WatchRow.Tone)));
                var grid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,58,56"),
                    Margin = new Thickness(2, 1),
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children = { symbol, name },
                        },
                        last,
                        change,
                    },
                };
                Grid.SetColumn(last, 1);
                Grid.SetColumn(change, 2);
                return grid;
            }, supportsRecycling: true),
        };
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is WatchRow row)
            {
                _context.OpenSymbol(row.Symbol, row.Name);
            }
        };
        _context.Watchlist.CollectionChanged += (_, _) => SyncRows();
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { addRow, _list },
        };
        Grid.SetRow(_list, 1);
        SyncRows();
    }

    public void Update()
    {
        SyncRows();
        foreach (var row in _rows)
        {
            row.Update(_context.QuoteLookup(row.Symbol));
        }
    }

    private void SyncRows()
    {
        var symbols = _context.Watchlist.Select(item => item.Symbol).ToHashSet(StringComparer.Ordinal);
        for (var index = _rows.Count - 1; index >= 0; index--)
        {
            if (!symbols.Contains(_rows[index].Symbol)) _rows.RemoveAt(index);
        }
        var existing = _rows.Select(row => row.Symbol).ToHashSet(StringComparer.Ordinal);
        foreach (var item in _context.Watchlist)
        {
            if (!existing.Contains(item.Symbol))
            {
                _rows.Add(new WatchRow(item.Symbol, item.Name));
            }
        }
        var order = _context.Watchlist.Select(item => item.Symbol).ToList();
        for (var target = 0; target < order.Count; target++)
        {
            var current = _rows.IndexOf(_rows.FirstOrDefault(row => row.Symbol == order[target])!);
            if (current >= 0 && current != target)
            {
                _rows.Move(current, target);
            }
        }
    }

    private async Task AddSymbolAsync()
    {
        var query = _entry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query)) return;
        _entry.IsEnabled = false;
        try
        {
            var resolved = await _context.ResolveSymbol(query);
            var symbol = resolved?.Instrument.InstrumentId ?? query.ToUpperInvariant();
            var name = resolved?.Instrument.Name ?? "";
            if (resolved is null && !symbol.Contains('.'))
            {
                var exchange = InferExchange(symbol);
                if (exchange.Length > 0) symbol = exchange + "." + symbol;
            }
            var existing = _context.Watchlist.FirstOrDefault(item => item.Symbol == symbol);
            if (existing is null)
            {
                _context.Watchlist.Add(new WatchItem(symbol, name));
                SyncRows();
            }
            else if (existing.Name.Length == 0 && name.Length > 0)
            {
                _context.Watchlist[_context.Watchlist.IndexOf(existing)] = existing with { Name = name };
                SyncRows();
            }
            _entry.Text = "";
        }
        finally
        {
            _entry.IsEnabled = true;
        }
    }

    private static string InferExchange(string symbol)
    {
        if (StartsWithAny(symbol, ["RB", "CU", "AU", "AG", "AL", "ZN", "NI", "SN", "PB", "HC", "SS"]))
            return "SHFE";
        if (StartsWithAny(symbol, ["SA", "MA", "TA", "SR", "CF", "RM", "OI", "FG", "AP", "UR"]))
            return "CZCE";
        if (StartsWithAny(symbol, ["IF", "IC", "IH", "IM"]))
            return "CFFEX";
        if (StartsWithAny(symbol, ["M", "Y", "P", "C", "CS", "I", "J", "JM", "EG", "PP", "L", "V", "PVC"]))
            return "DCE";
        return "";
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItem is not WatchRow row) return;
        var item = _context.Watchlist.FirstOrDefault(candidate => candidate.Symbol == row.Symbol);
        if (item is not null) _context.Watchlist.Remove(item);
    }

    private static bool StartsWithAny(string value, IReadOnlyList<string> prefixes) =>
        prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.Ordinal));
}
