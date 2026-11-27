using System.Collections.ObjectModel;
using TqSdk.Ui;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TqSdk.Catalog;
using TqSdk.MarketData.Client;
using TqSdk.Table;

namespace TqSdk.Desktop;

/// <summary>
/// 可复用的自选组件：多标签、标签增删改名、独立合约列表，以及每个标签独立的
/// 列顺序/列宽（由 TradingTableView + TableLayoutStore 持久化）。
/// 主窗口、自定义页与浮动窗口共享同一个 WatchlistManager。
/// </summary>
internal class WatchlistView : UserControl
{
    private readonly WatchlistManager _manager;
    private readonly Func<string, Task<InstrumentSearchResult?>> _resolve;
    private readonly Func<string, int, IReadOnlyList<InstrumentSearchResult>> _searchSymbols;
    private readonly Action<string, string> _openSymbol;
    private readonly Func<string, QuoteSnapshot?> _quoteLookup;
    private readonly StackPanel _tabStrip = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 2,
    };
    private readonly ContentControl _tableHost = new();
    private readonly AutoCompleteBox _entry;
    private readonly ObservableCollection<InstrumentSearchResult> _suggestions = [];
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly TextBlock _status;
    private WatchlistTab _activeTab;
    private TradingTableView<WatchItem>? _table;
    private bool _syncingSelection;
    private bool _updatingEntry;
    private int _searchGeneration;

    public WatchlistView(
        WatchlistManager manager,
        Func<string, Task<InstrumentSearchResult?>> resolve,
        Func<string, int, IReadOnlyList<InstrumentSearchResult>> searchSymbols,
        Action<string, string> openSymbol,
        Func<string, QuoteSnapshot?> quoteLookup,
        bool showSearch = true)
    {
        _manager = manager;
        _resolve = resolve;
        _searchSymbols = searchSymbols;
        _openSymbol = openSymbol;
        _quoteLookup = quoteLookup;
        _activeTab = manager.Tabs[0];

        _entry = new AutoCompleteBox
        {
            PlaceholderText = "合约代码 / 简称 / 拼音（模糊搜索）",
            FontSize = UiTokens.Fonts.Label,
            Height = 28,
            MinimumPrefixLength = 1,
            FilterMode = AutoCompleteFilterMode.None,
            IsTextCompletionEnabled = false,
            ItemsSource = _suggestions,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<InstrumentSearchResult>(
                (result, _) =>
                {
                    var instrument = result.Instrument;
                    var line = new Grid { ColumnDefinitions = new ColumnDefinitions("105,110,*") };
                    line.Children.Add(new TextBlock
                    {
                        Text = instrument.InstrumentId,
                        FontFamily = AppTheme.UiFontFamily,
                        FontSize = UiTokens.Fonts.Label,
                        Foreground = AppTheme.Text,
                    });
                    var name = new TextBlock
                    {
                        Text = instrument.Name,
                        FontSize = UiTokens.Fonts.Label,
                        Foreground = AppTheme.Muted,
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    Grid.SetColumn(name, 1);
                    line.Children.Add(name);
                    var product = new TextBlock
                    {
                        Text = instrument.ProductName,
                        FontSize = UiTokens.Fonts.Caption,
                        Foreground = AppTheme.Subtle,
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    Grid.SetColumn(product, 2);
                    line.Children.Add(product);
                    return line;
                },
                supportsRecycling: true),
        };
        var add = new Button { Content = "加入", Height = 28, Padding = new Thickness(8, 0) };
        var remove = new Button { Content = "移除", Height = 28, Padding = new Thickness(8, 0) };
        add.Click += (_, _) => _ = AddFromEntryAsync();
        remove.Click += (_, _) => RemoveSelected();
        _entry.TextChanged += (_, _) => OnEntryTextChanged();
        _entry.SelectionChanged += OnEntrySelectionChanged;
        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await SearchSuggestionsAsync(_entry.Text?.Trim());
        };
        _entry.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            _ = AddFromEntryAsync();
        };
        var addRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,5,44,5,44"),
            Margin = new Thickness(5, 3, 5, 3),
            Children = { _entry, add, remove },
        };
        Grid.SetColumn(add, 2);
        Grid.SetColumn(remove, 4);

        var addTab = new Button
        {
            Content = "+",
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            FontSize = UiTokens.Fonts.Subtitle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(addTab, "新建自选标签");
        addTab.Click += (_, _) => AddTab();
        var tabScroll = new ScrollViewer
        {
            Content = _tabStrip,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var tabBar = new DockPanel { Height = 28, Margin = new Thickness(0, 0, 0, 2) };
        DockPanel.SetDock(addTab, Avalonia.Controls.Dock.Right);
        tabBar.Children.Add(addTab);
        tabBar.Children.Add(tabScroll);

        _status = new TextBlock
        {
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0),
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions(showSearch ? "Auto,Auto,Auto,*" : "Auto,Auto,*"),
        };
        root.Children.Add(tabBar);
        _statusRow = new Grid { Children = { _status } };
        root.Children.Add(_statusRow);
        root.Children.Add(_tableHost);
        if (showSearch)
        {
            root.Children.Add(addRow);
            Grid.SetRow(addRow, 1);
            Grid.SetRow(_statusRow, 2);
            Grid.SetRow(_tableHost, 3);
        }
        else
        {
            Grid.SetRow(_statusRow, 1);
            Grid.SetRow(_tableHost, 2);
        }
        Content = root;

        AttachedToVisualTree += (_, _) => HookManager();
        DetachedFromVisualTree += (_, _) => UnhookManager();
        RebuildTabStrip();
        SelectTab(_activeTab, force: true);
        UpdateStatus();
    }

    private readonly Grid _statusRow;
    private bool _managerHooked;

    internal WatchlistTab ActiveTab => _activeTab;
    internal System.Collections.ObjectModel.ObservableCollection<WatchItem> ActiveItems => _activeTab.Items;
    internal WatchlistManager Manager => _manager;
    internal TradingTableView<WatchItem>? Table => _table;
    internal int SuggestionCount => _suggestions.Count;
    internal string? EntryTextForTest => _entry.Text;

    internal void SetSearchTextForTest(string text)
    {
        _entry.Focus();
        _entry.Text = text;
    }

    private Window? OwnerWindow => TopLevel.GetTopLevel(this) as Window;

    /// <summary>行情定时器调用：刷新所有标签页的数据；当前表格由属性绑定实时更新。</summary>
    public void Update() => _manager.UpdateAll(_quoteLookup);

    internal Task PromptAddAsync()
    {
        FocusAddEntry();
        return Task.CompletedTask;
    }

    internal void FocusAddEntry()
    {
        _entry.Focus();
    }

    private async Task AddFromEntryAsync()
    {
        var query = _entry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query)) return;
        if (_entry.SelectedItem is InstrumentSearchResult selected)
        {
            AddResolved(selected);
            return;
        }
        await AddQueryAsync(query);
    }

    private void OnEntryTextChanged()
    {
        if (_updatingEntry) return;
        var query = _entry.Text?.Trim();
        _searchTimer.Stop();
        if (string.IsNullOrWhiteSpace(query))
        {
            _suggestions.Clear();
            return;
        }
        _searchTimer.Start();
    }

    private void OnEntrySelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingEntry || _entry.SelectedItem is not InstrumentSearchResult result) return;
        AddResolved(result);
    }

    private void AddResolved(InstrumentSearchResult result)
    {
        _updatingEntry = true;
        try
        {
            AddSymbol(result.Instrument.InstrumentId, result.Instrument.Name);
            _entry.Text = "";
            _entry.SelectedItem = null;
            _suggestions.Clear();
        }
        finally
        {
            _updatingEntry = false;
        }
    }

    private async Task SearchSuggestionsAsync(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            _suggestions.Clear();
            return;
        }
        var generation = Interlocked.Increment(ref _searchGeneration);
        IReadOnlyList<InstrumentSearchResult> results;
        try
        {
            results = await Task.Run(() => _searchSymbols(query, 20));
        }
        catch
        {
            return;
        }
        if (generation != Volatile.Read(ref _searchGeneration)
            || !string.Equals(_entry.Text?.Trim(), query, StringComparison.Ordinal))
        {
            return;
        }
        _suggestions.Clear();
        foreach (var result in results) _suggestions.Add(result);
        if (_suggestions.Count > 0) _entry.IsDropDownOpen = true;
    }

    internal async Task AddQueryAsync(string query)
    {
        _entry.IsEnabled = false;
        try
        {
            var resolved = await Task.Run(() => _searchSymbols(query, 1).FirstOrDefault())
                           ?? await _resolve(query);
            if (resolved is not null)
            {
                AddResolved(resolved);
                return;
            }
            var symbol = resolved?.Instrument.InstrumentId ?? query.ToUpperInvariant();
            var name = resolved?.Instrument.Name ?? "";
            if (resolved is null && !symbol.Contains('.'))
            {
                UpdateStatus("未找到合约: " + query, error: true);
                return;
            }
            AddSymbol(symbol, name);
            _updatingEntry = true;
            _entry.Text = "";
            _suggestions.Clear();
            _updatingEntry = false;
        }
        finally
        {
            _entry.IsEnabled = true;
        }
    }

    /// <summary>向当前标签页添加/选中合约；重复代码不会重复插入。</summary>
    internal WatchItem AddSymbol(string symbol, string name)
    {
        var existing = _activeTab.Items.FirstOrDefault(item => item.Symbol == symbol);
        if (existing is not null)
        {
            if (existing.Name.Length == 0 && name.Length > 0) existing.Name = name;
            SelectSymbol(symbol);
            return existing;
        }
        var item = new WatchItem(symbol, name);
        _activeTab.Items.Add(item);
        SelectSymbol(symbol);
        UpdateStatus($"已添加 {symbol}");
        return item;
    }

    internal void SelectSymbol(string symbol)
    {
        if (_table is null) return;
        _syncingSelection = true;
        _table.SelectRowByKey(symbol);
        _syncingSelection = false;
    }

    internal void RemoveSelected()
    {
        if (_table?.SelectedItem is not WatchItem item) return;
        _activeTab.Items.Remove(item);
        UpdateStatus($"已移除 {item.Symbol}");
    }

    /// <summary>把合约移动到 insertIndex（先移除源行再插入的下标）。</summary>
    internal bool MoveWatchItem(WatchItem row, int insertIndex)
    {
        var from = _activeTab.Items.IndexOf(row);
        if (from < 0 || _activeTab.Items.Count < 2) return false;
        var to = Math.Clamp(insertIndex, 0, _activeTab.Items.Count - 1);
        if (from == to) return false;
        _activeTab.Items.Move(from, to);
        UpdateStatus($"已调整 {row.Symbol} 的顺序");
        return true;
    }

    internal void SelectTabForTest(WatchlistTab tab) => SelectTab(tab, force: true);

    internal void AddTab()
    {
        var tab = _manager.AddTab();
        RebuildTabStrip();
        SelectTab(tab, force: true);
    }

    internal void RenameTab(WatchlistTab tab)
    {
        var owner = OwnerWindow;
        if (owner is null) return;
        _ = RenameTabAsync(owner, tab);
    }

    private async Task RenameTabAsync(Window owner, WatchlistTab tab)
    {
        var name = await TextPromptWindow.ShowAsync(owner, "重命名自选标签", tab.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        _manager.RenameTab(tab, name);
        RebuildTabStrip();
        UpdateStatus($"标签已重命名为 {name.Trim()}");
    }

    private void DeleteTab(WatchlistTab tab)
    {
        if (!_manager.RemoveTab(tab))
        {
            UpdateStatus("至少保留一个自选标签", error: true);
            return;
        }
        if (ReferenceEquals(tab, _activeTab))
        {
            _activeTab = _manager.Tabs[0];
            SelectTab(_activeTab, force: true);
        }
        RebuildTabStrip();
    }

    private void SelectTab(WatchlistTab tab, bool force = false)
    {
        if (!_manager.Tabs.Contains(tab))
        {
            tab = _manager.Tabs[0];
        }
        if (!force && ReferenceEquals(tab, _activeTab) && _table is not null) return;
        _activeTab = tab;
        BuildTable();
        RebuildTabStrip();
        UpdateStatus();
        ActiveTabChanged?.Invoke(this, EventArgs.Empty);
    }

    internal event EventHandler? ActiveTabChanged;

    private void BuildTable()
    {
        var table = new TradingTableView<WatchItem>(
            _activeTab.TableId,
            CreateColumns(),
            _manager.TableLayouts,
            rowKey: row => row.Symbol,
            theme: new TableTheme(
                AppTheme.Text,
                AppTheme.Muted,
                AppTheme.Gold,
                AppTheme.Up,
                AppTheme.Down,
                AppTheme.PanelAlt));
        table.CanReorderRows = true;
        table.RowReorderRequested += (_, args) => MoveWatchItem(args.Row, args.InsertIndex);
        ToolTip.SetTip(table, "拖动合约行可调整顺序");
        table.SetRows(_activeTab.Items);
        table.SelectionChanged += (_, _) =>
        {
            if (_syncingSelection || table.SelectedItem is not WatchItem row) return;
            _openSymbol(row.Symbol, row.Name);
        };
        table.RowActivated += (_, row) => _openSymbol(row.Symbol, row.Name);
        table.ContextMenuFactory = row =>
        {
            var menu = new ContextMenu();
            var open = new MenuItem { Header = "打开图表" };
            open.Click += (_, _) => _openSymbol(row.Symbol, row.Name);
            var remove = new MenuItem { Header = "移除自选" };
            remove.Click += (_, _) => _activeTab.Items.Remove(row);
            menu.Items.Add(open);
            menu.Items.Add(remove);
            return menu;
        };
        table.AddHandler(
            PointerWheelChangedEvent,
            OnWheel,
            Avalonia.Interactivity.RoutingStrategies.Tunnel,
            handledEventsToo: true);
        table.DetachedFromVisualTree += (_, _) => _manager.SaveTableLayouts();
        _table = table;
        _tableHost.Content = table;
    }

    private void OnWheel(object? sender, PointerWheelEventArgs args)
    {
        if (args.Delta.Y == 0) return;
        args.Handled = true;
        _table?.SelectOffset(args.Delta.Y < 0 ? 1 : -1);
    }

    private void HookManager()
    {
        if (_managerHooked) return;
        _manager.Changed += OnManagerChanged;
        _managerHooked = true;
    }

    private void UnhookManager()
    {
        if (!_managerHooked) return;
        _manager.Changed -= OnManagerChanged;
        _managerHooked = false;
    }

    private void OnManagerChanged(object? sender, EventArgs args)
    {
        if (!_manager.Tabs.Contains(_activeTab))
        {
            _activeTab = _manager.Tabs[0];
            SelectTab(_activeTab, force: true);
            return;
        }
        RebuildTabStrip();
        // 当前标签页的合约增减后刷新表格；行情价格由单元格绑定自动更新。
        _table?.SetRows(_activeTab.Items);
    }

    private void RebuildTabStrip()
    {
        _tabStrip.Children.Clear();
        foreach (var tab in _manager.Tabs)
        {
            var active = ReferenceEquals(tab, _activeTab);
            var label = new TextBlock
            {
                Text = tab.Name,
                FontSize = UiTokens.Fonts.Label,
                Foreground = active ? AppTheme.Text : AppTheme.Muted,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var close = new Button
            {
                Content = "×",
                Width = 16,
                Height = 20,
                Padding = new Thickness(0),
                FontSize = UiTokens.Fonts.Caption,
                Background = Brushes.Transparent,
                Foreground = AppTheme.Muted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
            };
            ToolTip.SetTip(close, "删除标签");
            close.Click += (_, args) =>
            {
                args.Handled = true;
                DeleteTab(tab);
            };
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { label, close },
            };
            var border = new Border
            {
                Child = content,
                Padding = new Thickness(7, 2, 3, 2),
                Margin = new Thickness(0, 0, 1, 0),
                Background = active ? AppTheme.PanelAlt : Brushes.Transparent,
                BorderBrush = active ? AppTheme.Gold : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(2),
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            border.PointerPressed += (_, args) =>
            {
                if (args.GetCurrentPoint(border).Properties.IsRightButtonPressed) return;
                SelectTab(tab);
                args.Handled = true;
            };
            border.DoubleTapped += (_, args) =>
            {
                RenameTab(tab);
                args.Handled = true;
            };
            var menu = new ContextMenu();
            var rename = new MenuItem { Header = "重命名" };
            rename.Click += (_, _) => RenameTab(tab);
            var delete = new MenuItem { Header = "删除标签" };
            delete.Click += (_, _) => DeleteTab(tab);
            menu.Items.Add(rename);
            menu.Items.Add(delete);
            border.ContextMenu = menu;
            _tabStrip.Children.Add(border);
        }
    }

    private void UpdateStatus(string? message = null, bool error = false)
    {
        _status.Text = message ?? $"{_activeTab.Name} · {_activeTab.Items.Count} 个合约";
        _status.Foreground = error ? AppTheme.Down : AppTheme.Muted;
    }

    private static IReadOnlyList<TableColumn<WatchItem>> CreateColumns() =>
    [
        Column("symbol", "合约", row => row.Symbol, 145, HorizontalAlignment.Left, "Symbol", false, AppTheme.Text, true),
        Column("name", "名称", row => row.Name, 90, HorizontalAlignment.Left, "Name", false, AppTheme.Muted, true),
        Column("last", "最新", row => row.Last, 74, HorizontalAlignment.Right, "Last", true, AppTheme.Text, true),
        Column("delta", "涨跌", row => row.Delta, 62, HorizontalAlignment.Right, "Delta", true, AppTheme.Text, true),
        Column("change", "涨幅", row => row.Change, 64, HorizontalAlignment.Right, "Change", true, AppTheme.Text, true),
        Column("volume", "成交", row => row.Volume, 80, HorizontalAlignment.Right, "Volume", false, AppTheme.Muted, true),
        Column("openInterest", "持仓", row => row.OpenInterest, 80, HorizontalAlignment.Right, "OpenInterest", false, AppTheme.Muted, true),
        Column("oiChange", "增仓", row => row.OiChange, 70, HorizontalAlignment.Right, "OiChange", false, AppTheme.Muted, true),
    ];

    private static TableColumn<WatchItem> Column(
        string key,
        string header,
        Func<WatchItem, object?> value,
        double width,
        HorizontalAlignment alignment,
        string property,
        bool tone,
        IBrush foreground,
        bool compact) => new()
        {
            Key = key,
            Header = header,
            Value = value,
            Width = width,
            MinWidth = 48,
            Alignment = alignment,
            CellFactory = row =>
            {
                var block = new TextBlock
                {
                    DataContext = row,
                    FontSize = compact ? UiTokens.Fonts.Caption : UiTokens.Fonts.Label,
                    FontFamily = AppTheme.UiFontFamily,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = alignment,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(5, 0),
                    Foreground = foreground,
                };
                block.Bind(TextBlock.TextProperty, new Binding(property));
                if (tone) block.Bind(TextBlock.ForegroundProperty, new Binding(nameof(WatchItem.Tone)));
                return block;
            },
        };
}
