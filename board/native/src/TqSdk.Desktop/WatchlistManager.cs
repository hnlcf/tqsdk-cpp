using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using TqSdk.MarketData.Client;
using TqSdk.Table;

namespace TqSdk.Desktop;

/// <summary>
/// 一个自选标签页。合约顺序由 Items 维护；列顺序/列宽由 TableLayoutStore
/// 按 TableId 独立保存，因此每个标签页拥有自己的表格偏好。
/// </summary>
internal sealed class WatchlistTab : INotifyPropertyChanged
{
    private string _name;

    public WatchlistTab(string id, string name, IEnumerable<WatchItem>? items = null)
    {
        Id = id;
        _name = name;
        Items = items is null ? [] : new ObservableCollection<WatchItem>(items);
    }

    public string Id { get; }
    public string TableId => "watchlist-" + Id;
    public ObservableCollection<WatchItem> Items { get; }
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 全终端共享的自选集合：主窗口、自定义页和浮动自选窗口读取同一份标签页数据。
/// 任何标签页增删/改名/合约变动都会立即写入 watchlist.json；列偏好由 TableLayoutStore 保存。
/// </summary>
internal sealed class WatchlistManager
{
    private readonly WatchlistStore _store;
    private readonly ObservableCollection<WatchlistTab> _tabs = [];
    private readonly TableLayoutStore _tableLayouts;
    private bool _suppressSave;

    public WatchlistManager(WatchlistStore? store = null, TableLayoutStore? tableLayouts = null)
    {
        _store = store ?? new WatchlistStore();
        _tableLayouts = tableLayouts ?? new TableLayoutStore(
            Environment.GetEnvironmentVariable("TQSDK_TABLE_LAYOUT_PATH")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "tables.json"));
        var state = _store.LoadState();
        _suppressSave = true;
        foreach (var tabState in state.Tabs)
        {
            var tab = new WatchlistTab(
                tabState.Id,
                tabState.Name,
                tabState.Items.Select(entry => new WatchItem(entry.Symbol, entry.Name)));
            Attach(tab);
            _tabs.Add(tab);
        }
        if (_tabs.Count == 0) AddTabCore("自选 1");
        _suppressSave = false;
    }

    public ObservableCollection<WatchlistTab> Tabs => _tabs;
    public TableLayoutStore TableLayouts => _tableLayouts;
    public bool HasEntries => _tabs.Any(tab => tab.Items.Count > 0);

    public event EventHandler? Changed;

    public IEnumerable<WatchItem> AllItems => _tabs.SelectMany(tab => tab.Items);

    public string[] AllSymbols => AllItems
        .Select(item => item.Symbol)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    public WatchlistTab AddTab(string? name = null)
    {
        var tab = AddTabCore(name);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public bool RemoveTab(WatchlistTab tab)
    {
        if (_tabs.Count <= 1 || !_tabs.Contains(tab)) return false;
        Detach(tab);
        _tabs.Remove(tab);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool RenameTab(WatchlistTab tab, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || !_tabs.Contains(tab)) return false;
        tab.Name = trimmed;
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Seed(IEnumerable<WatchlistEntry> entries)
    {
        var first = _tabs[0];
        if (first.Items.Count > 0) return;
        _suppressSave = true;
        foreach (var entry in entries)
        {
            if (first.Items.All(item => item.Symbol != entry.Symbol))
            {
                first.Items.Add(new WatchItem(entry.Symbol, entry.Name));
            }
        }
        _suppressSave = false;
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateAll(Func<string, QuoteSnapshot?> lookup)
    {
        foreach (var item in AllItems)
        {
            item.Update(lookup(item.Symbol));
        }
    }

    public string? FindName(string symbol) =>
        AllItems.FirstOrDefault(item => item.Symbol == symbol)?.Name;

    /// <summary>列宽/列顺序变化后由 WatchlistView 调用，触发 table 布局落盘。</summary>
    public void SaveTableLayouts()
    {
        try
        {
            _tableLayouts.Save();
        }
        catch (Exception exception)
        {
            AppLog.Warn("Watchlist", "save table layout failed", exception);
        }
    }

    private WatchlistTab AddTabCore(string? name)
    {
        string finalName;
        if (string.IsNullOrWhiteSpace(name))
        {
            var number = 1;
            while (_tabs.Any(tab => tab.Name == $"自选 {number}")) number++;
            finalName = $"自选 {number}";
        }
        else
        {
            finalName = name.Trim();
            var baseName = finalName;
            var suffix = 2;
            while (_tabs.Any(tab => tab.Name == finalName))
            {
                finalName = $"{baseName} {suffix++}";
            }
        }
        var tab = new WatchlistTab(
            "w" + Guid.NewGuid().ToString("N")[..8],
            finalName);
        Attach(tab);
        _tabs.Add(tab);
        return tab;
    }

    private void Attach(WatchlistTab tab)
    {
        tab.Items.CollectionChanged += OnItemsChanged;
        tab.PropertyChanged += OnTabPropertyChanged;
    }

    private void Detach(WatchlistTab tab)
    {
        tab.Items.CollectionChanged -= OnItemsChanged;
        tab.PropertyChanged -= OnTabPropertyChanged;
    }

    private void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WatchlistTab.Name)) return;
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Save()
    {
        if (_suppressSave) return;
        _store.SaveState(new WatchlistState
        {
            Tabs = _tabs.Select(tab => new WatchlistTabState
            {
                Id = tab.Id,
                Name = tab.Name,
                Items = tab.Items
                    .Select(item => new WatchlistEntry(item.Symbol, item.Name))
                    .ToList(),
            }).ToList(),
        });
    }
}
