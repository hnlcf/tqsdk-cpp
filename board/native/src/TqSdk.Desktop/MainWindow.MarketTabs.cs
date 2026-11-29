using System.Collections.ObjectModel;
using TqSdk.Ui;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;
using TqSdk.Table;

namespace TqSdk.Desktop;

/// <summary>
/// 主窗口的“合约列表 / 期权”标签页逻辑。拆成 partial 文件，避免 MainWindow
/// 继续膨胀；字段仍由主窗口共享（catalog/rest/quote stream）。
/// </summary>
public partial class MainWindow
{
    private readonly ObservableCollection<ContractRow> _contractRows = [];
    private readonly HashSet<string> _contractSymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _contractRowIndex = new(StringComparer.Ordinal);
    private TradingTableView<ContractRow> _contractTable = null!;
    private const int ContractQuoteSubscriptionLimit = 500;
    private readonly ObservableCollection<OptionRow> _callRows = [];
    private readonly ObservableCollection<OptionRow> _putRows = [];
    private readonly OptionTQuoteControl _optionTQuote;
    private readonly HashSet<string> _optionSymbols = new(StringComparer.Ordinal);
    private static readonly int[] OptionStrikeRanges = [10, 20, 30, 60, 120];
    private static readonly (string Label, long DurationNs)[] OptionChartPeriods =
    [
        ("1m", 60_000_000_000),
        ("5m", 300_000_000_000),
        ("15m", 900_000_000_000),
        ("30m", 1_800_000_000_000),
        ("1h", 3_600_000_000_000),
        ("1d", 86_400_000_000_000),
    ];
    private readonly List<PayoffLeg> _payoffLegs = [];
    private bool _rebuildingPayoffLegs;
    private bool _comboOrdering;
    private readonly List<OptionProductDto> _optionProducts = [];
    private bool _optionSelectorsUpdating;
    private ContractScope _contractScope = ContractScope.All;
    private string? _contractExchange;
    private string? _contractProduct;
    private OptionPayoffControl _payoff = null!;
    private string _optionUnderlying = "";
    private double _optionSpot;
    private string? _optionChartSymbol;
    private int _optionChartGeneration;
    private int _underlyingChartGeneration;
    private readonly OptionsPageStateStore _optionsStore = new();
    private OptionsPageState _optionsState = new();
    private bool _optionTopWidthUserResized;
    private readonly DispatcherTimer _optionsSaveTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(500),
    };
    private bool _optionsChainLoaded;
    private readonly DispatcherTimer _contractSearchTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(120),
    };

    private void OnContractSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _contractSearchTimer.Stop();
        _contractSearchTimer.Start();
    }

    private void RebuildContractScopeTabs()
    {
        if (_catalog is not { IsReady: true }) return;
        ContractScopeTabs.Children.Clear();
        AddContractScopeButton("全部合约", ContractScope.All, null);
        AddContractScopeButton("主连", ContractScope.Main, null);
        AddContractScopeButton("指数", ContractScope.Index, null);
        foreach (var exchange in ContractBrowser.Exchanges(_catalog.All))
        {
            AddContractScopeButton(
                ContractBrowser.ExchangeLabel(exchange), ContractScope.Exchange, exchange);
        }
    }

    private void AddContractScopeButton(string label, ContractScope scope, string? exchange)
    {
        var active = _contractScope == scope
                     && string.Equals(_contractExchange, exchange, StringComparison.Ordinal);
        var button = new Button
        {
            Content = label,
            Height = 26,
            Padding = new Thickness(12, 0),
            FontSize = UiTokens.Fonts.Label,
        };
        button.Classes.Add("period");
        if (active) button.Classes.Add("active");
        button.Click += (_, _) => SelectContractScope(scope, exchange);
        ContractScopeTabs.Children.Add(button);
    }

    private void SelectContractScope(ContractScope scope, string? exchange)
    {
        _contractScope = scope;
        _contractExchange = exchange;
        _contractProduct = null;
        RebuildContractScopeTabs();
        RebuildContractProductTabs();
        RefreshContractList(ContractSearchBox.Text ?? "");
    }

    private void RebuildContractProductTabs()
    {
        ContractProductTabs.Children.Clear();
        if (_contractScope != ContractScope.Exchange
            || _catalog is not { IsReady: true }
            || string.IsNullOrWhiteSpace(_contractExchange))
        {
            ContractProductTabsScroll.IsVisible = false;
            return;
        }
        var products = ContractBrowser.Products(_catalog.All, _contractExchange);
        if (products.Count == 0)
        {
            ContractProductTabsScroll.IsVisible = false;
            return;
        }
        if (_contractProduct is null
            || products.All(product => !string.Equals(product.Product, _contractProduct, StringComparison.Ordinal)))
        {
            _contractProduct = products[0].Product;
        }
        foreach (var product in products)
        {
            var active = string.Equals(product.Product, _contractProduct, StringComparison.Ordinal);
            var button = new Button
            {
                Content = product.Label,
                Height = 26,
                Padding = new Thickness(10, 0),
                FontSize = UiTokens.Fonts.Label,
            };
            button.Classes.Add("period");
            if (active) button.Classes.Add("active");
            var selectedProduct = product.Product;
            button.Click += (_, _) =>
            {
                _contractProduct = selectedProduct;
                RebuildContractProductTabs();
                RefreshContractList(ContractSearchBox.Text ?? "");
            };
            ContractProductTabs.Children.Add(button);
        }
        ContractProductTabsScroll.IsVisible = true;
    }

    private void InitializeContractTable()
    {
        _contractTable = new TradingTableView<ContractRow>(
            "contract-list",
            new TableColumn<ContractRow>[]
            {
                new()
                {
                    Key = "symbol",
                    Header = "合约",
                    Width = 180,
                    Value = row => row.InstrumentId,
                },
                new()
                {
                    Key = "name",
                    Header = "名称",
                    Width = 130,
                    Value = row => row.Name,
                },
                new()
                {
                    Key = "exchange",
                    Header = "交易所",
                    Width = 80,
                    Value = row => row.ExchangeId,
                },
                new()
                {
                    Key = "product",
                    Header = "品种",
                    Width = 120,
                    Value = row => row.ProductName,
                },
                new()
                {
                    Key = "class",
                    Header = "类型",
                    Width = 80,
                    Value = row => row.ClassText,
                },
                new()
                {
                    Key = "expire",
                    Header = "到期",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.ExpireText,
                },
                new()
                {
                    Key = "last",
                    Header = "最新价",
                    Width = 90,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.LastText,
                    SortValue = row => row.LastSort,
                },
                new()
                {
                    Key = "open_interest",
                    Header = "持仓量",
                    Width = 90,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.OpenInterestText,
                    SortValue = row => row.OpenInterestSort,
                },
                new()
                {
                    Key = "margin",
                    Header = "保证金率",
                    Width = 90,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.MarginRateText,
                    SortValue = row => row.MarginRateSort,
                },
            },
            _watchlistManager.TableLayouts,
            row => row.InstrumentId,
            AppTheme.TableTheme);
        _contractTable.SetEmptyText("暂无匹配合约");
        _contractTable.RowActivated += (_, row) => OpenContract(row);
        _contractTable.ContextMenuFactory = BuildContractMenu;
        _contractTable.DetachedFromVisualTree += (_, _) => _watchlistManager.SaveTableLayouts();
        ContractTableHost.Content = _contractTable;
    }

    private void RefreshContractList(string query)
    {
        if (_catalog is not { IsReady: true }) return;
        IEnumerable<InstrumentDto> source = string.IsNullOrWhiteSpace(query)
            ? _catalog.All
            : _catalog.Search(query, 5_000).Select(result => result.Instrument);
        var items = ContractBrowser.Apply(
            source, _contractScope, _contractExchange, _contractProduct).ToArray();
        _contractRows.Clear();
        _contractRowIndex.Clear();
        foreach (var instrument in items)
        {
            _contractRowIndex[instrument.InstrumentId] = _contractRows.Count;
            _contractRows.Add(ContractRow.From(
                instrument,
                LookupQuote(instrument.InstrumentId),
                instrument.PriceDecs ?? 1));
        }
        _contractTable.SetRows(_contractRows);
        _contractSymbols.Clear();
        foreach (var instrument in items.Take(ContractQuoteSubscriptionLimit))
        {
            _contractSymbols.Add(instrument.InstrumentId);
        }
        ContractCountText.Text = items.Length == _contractSymbols.Count
            ? $"{items.Length:N0} 个合约 · 行情已订阅"
            : $"{items.Length:N0} 个合约 · 行情订阅 {_contractSymbols.Count:N0}";
        RefreshStreamSubscriptionIfChanged();
    }

    /// <summary>
    /// 合约列表只订阅当前筛选结果的前 500 个合约，避免“全部合约”一次订阅 2.8 万路；
    /// 每 250ms 只刷新这些行的最新价/持仓量，表格滚动和选中由行键保持。
    /// </summary>
    private void RefreshContractQuotes()
    {
        if (_contractRows.Count == 0 || _contractSymbols.Count == 0) return;
        var changed = false;
        foreach (var symbol in _contractSymbols)
        {
            if (!_contractRowIndex.TryGetValue(symbol, out var index)) continue;
            var current = _contractRows[index];
            var next = ContractRow.From(
                current.Instrument,
                LookupQuote(symbol),
                current.Instrument.PriceDecs ?? 1);
            if (next.LastText == current.LastText
                && next.OpenInterestText == current.OpenInterestText)
            {
                continue;
            }
            _contractRows[index] = next;
            changed = true;
        }
        if (changed) _contractTable.SetRows(_contractRows);
    }

    private void OpenContract(ContractRow row)
    {
        MainTabs.SelectedIndex = 0;
        _ = OpenSymbolAsync(row.InstrumentId, row.Name);
    }

    private ContextMenu BuildContractMenu(ContractRow row)
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "打开图表" };
        open.Click += (_, _) => OpenContract(row);
        var watch = new MenuItem { Header = "加入自选" };
        watch.Click += (_, _) => _mainWatchlist.AddSymbol(row.InstrumentId, row.Name);
        var copy = new MenuItem { Header = "复制合约代码" };
        copy.Click += async (_, _) =>
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(row.InstrumentId);
        };
        menu.Items.Add(open);
        menu.Items.Add(watch);
        menu.Items.Add(copy);
        return menu;
    }

    private void OnContractSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _contractSearchTimer.Stop();
            RefreshContractList(ContractSearchBox.Text ?? "");
            var first = _contractTable.VisibleRows.FirstOrDefault();
            if (first is not null) OpenContract(first);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ContractSearchBox.Text = "";
            e.Handled = true;
        }
    }

    private void OnOptionExchangeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_optionSelectorsUpdating) return;
        PopulateOptionProductChoices(load: true);
    }

    private void OnOptionProductChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_optionSelectorsUpdating) return;
        PopulateOptionContractChoices(load: true);
    }

    private async void OnOptionContractChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_optionSelectorsUpdating) return;
        if (OptionContractBox.SelectedItem is OptionProductDto product)
        {
            await LoadOptionChainAsync(product.UnderlyingSymbol);
        }
    }

    private void OnOptionShowGreeksChanged(object? sender, RoutedEventArgs e)
    {
        _optionsState.ShowGreeks = OptionShowGreeksBox.IsChecked == true;
        _optionTQuote.SetShowGreeks(_optionsState.ShowGreeks);
        QueueOptionsPageStateSave();
    }

    private async void OnOptionColumnsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var selection = await OptionColumnsWindow.ShowAsync(
            owner,
            _optionsState.OptionColumns,
            _optionsState.HiddenOptionColumns,
            _optionsState.CompactRows);
        if (selection is null) return;
        _optionsState.OptionColumns = selection.Order;
        _optionsState.HiddenOptionColumns = selection.Hidden;
        _optionsState.CompactRows = selection.Compact;
        _optionTQuote.SetColumns(
            _optionsState.OptionColumns,
            _optionsState.HiddenOptionColumns,
            _optionsState.CompactRows);
        QueueOptionsPageStateSave();
    }

    private void OnOptionStrikeRangeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_optionSelectorsUpdating) return;
        if (OptionStrikeRangeBox.SelectedItem is not int range) return;
        _optionsState.StrikeRange = range;
        QueueOptionsPageStateSave();
        if (_optionsChainLoaded && !string.IsNullOrWhiteSpace(_optionUnderlying))
        {
            _ = LoadOptionChainAsync(_optionUnderlying);
        }
    }

    private void PopulateOptionProductChoices(bool load)
    {
        var exchange = OptionExchangeBox.SelectedItem as string;
        var products = _optionProducts
            .Where(item => string.IsNullOrEmpty(exchange)
                           || string.Equals(item.Exchange, exchange, StringComparison.Ordinal))
            .GroupBy(item => item.Product, StringComparer.Ordinal)
            .Select(group => group.First().Product)
            .OrderBy(product => product, StringComparer.Ordinal)
            .ToArray();
        _optionSelectorsUpdating = true;
        OptionProductBox.ItemsSource = products;
        var productIndex = Array.FindIndex(products, item =>
            string.Equals(item, _optionsState.Product, StringComparison.Ordinal));
        OptionProductBox.SelectedIndex = productIndex >= 0 ? productIndex : products.Length > 0 ? 0 : -1;
        _optionSelectorsUpdating = false;
        PopulateOptionContractChoices(load);
    }

    private void PopulateOptionContractChoices(bool load)
    {
        var exchange = OptionExchangeBox.SelectedItem as string;
        var product = OptionProductBox.SelectedItem as string;
        var contracts = _optionProducts
            .Where(item => (string.IsNullOrEmpty(exchange)
                            || string.Equals(item.Exchange, exchange, StringComparison.Ordinal))
                           && (string.IsNullOrEmpty(product)
                               || string.Equals(item.Product, product, StringComparison.Ordinal)))
            .OrderBy(item => item.ExpireDatetime ?? 0)
            .ThenBy(item => item.UnderlyingSymbol, StringComparer.Ordinal)
            .ToArray();
        _optionSelectorsUpdating = true;
        OptionContractBox.ItemsSource = contracts;
        var contractIndex = Array.FindIndex(contracts, item =>
            string.Equals(item.UnderlyingSymbol, _optionsState.Underlying, StringComparison.Ordinal));
        OptionContractBox.SelectedIndex = contractIndex >= 0 ? contractIndex : contracts.Length > 0 ? 0 : -1;
        _optionSelectorsUpdating = false;
        if (load && contracts.Length > 0)
        {
            _ = LoadOptionChainAsync(contracts[0].UnderlyingSymbol);
        }
    }

    /// <summary>读取本地状态并套用布局比例、周期与收益曲线参数。</summary>
    private void ApplyOptionsPageState()
    {
        _optionsState = _optionsStore.Load();
        _optionsSaveTimer.Tick += (_, _) =>
        {
            _optionsSaveTimer.Stop();
            SaveOptionsPageState();
        };
        OptionTopSplitter.PointerPressed += (_, _) => _optionTopWidthUserResized = true;
        OptionTopSplitter.PointerReleased += (_, _) =>
        {
            _optionTopWidthUserResized = true;
            CaptureOptionTopWidth();
            QueueOptionsPageStateSave();
        };
        OptionVerticalSplitter.PointerReleased += (_, _) => QueueOptionsPageStateSave();
        OptionChartSplitter.PointerReleased += (_, _) => QueueOptionsPageStateSave();
        OptionPageGrid.RowDefinitions = new RowDefinitions(
            $"34,{_optionsState.TopRatio:0.###}*,4,{1 - _optionsState.TopRatio:0.###}*");
        ApplyOptionTopWidthColumns();
        OptionTopGrid.SizeChanged += (_, _) => OnOptionTopGridSizeChanged();
        OptionChartsGrid.ColumnDefinitions = new ColumnDefinitions(
            $"{_optionsState.ChartRatio:0.###}*,4,{1 - _optionsState.ChartRatio:0.###}*");
        OptionPayoffRangeBox.Value = (decimal)_optionsState.PayoffRange;
        OptionPayoffIvBox.Value = (decimal)_optionsState.PayoffIv;
        OptionPayoffDaysBox.Value = (decimal)_optionsState.PayoffDays;
        OptionChartPeriodBox.SelectedIndex =
            Math.Clamp(_optionsState.PeriodIndex, 0, OptionChartPeriods.Length - 1);
        var strikeIndex = Array.FindIndex(OptionStrikeRanges, value => value == _optionsState.StrikeRange);
        if (strikeIndex < 0)
        {
            strikeIndex = Enumerable.Range(0, OptionStrikeRanges.Length)
                .OrderBy(index => Math.Abs(OptionStrikeRanges[index] - _optionsState.StrikeRange))
                .First();
        }
        _optionSelectorsUpdating = true;
        OptionStrikeRangeBox.SelectedIndex = strikeIndex;
        OptionShowGreeksBox.IsChecked = _optionsState.ShowGreeks;
        _optionTQuote.SetShowGreeks(_optionsState.ShowGreeks);
        _optionTQuote.SetColumns(
            _optionsState.OptionColumns,
            _optionsState.HiddenOptionColumns,
            _optionsState.CompactRows);
        _optionSelectorsUpdating = false;
        AppLog.Info("Options", $"page state loaded exchange={_optionsState.Exchange} product={_optionsState.Product} underlying={_optionsState.Underlying} period={_optionsState.PeriodIndex}");
    }

    /// <summary>默认按 T 型报价:payoff = 3:1；用户拖拽后切换为固定像素宽度。</summary>
    private void ApplyOptionTopWidthColumns()
    {
        if (_optionsState.QuoteWidth > 1)
        {
            var width = ClampPayoffWidth(_optionsState.QuoteWidth, OptionTopGrid.Bounds.Width);
            OptionTopGrid.ColumnDefinitions = new ColumnDefinitions($"*,4,{width:0.###}");
            return;
        }
        if (OptionTopGrid.Bounds.Width > 1)
        {
            SetAutoOptionTopWidth();
            return;
        }
        OptionTopGrid.ColumnDefinitions = new ColumnDefinitions(
            $"*,4,{UiTokens.OptionsPage.PayoffMinWidth:0.###}");
    }

    /// <summary>自动模式：T 型报价:payoff = 3:1，窗口缩放后重新计算。</summary>
    private void SetAutoOptionTopWidth()
    {
        if (OptionTopGrid.Bounds.Width <= 1) return;
        var total = OptionTopGrid.Bounds.Width;
        var width = (total - 4) / (UiTokens.OptionsPage.QuoteToPayoffRatio + 1);
        width = ClampPayoffWidth(width, total);
        OptionTopGrid.ColumnDefinitions = new ColumnDefinitions($"*,4,{width:0.###}");
        AppLog.Debug("Options", $"auto payoff width {width:0.#} total={total:0.#}");
    }

    private void OnOptionTopGridSizeChanged()
    {
        if (_optionsState.QuoteWidth > 1)
        {
            ClampOptionTopWidth();
            return;
        }
        if (!_optionTopWidthUserResized) SetAutoOptionTopWidth();
    }

    internal static double ClampPayoffWidth(double width, double totalWidth)
    {
        var max = UiTokens.OptionsPage.PayoffMaxWidth;
        if (totalWidth > 1)
        {
            var available = totalWidth - 4 - UiTokens.OptionsPage.MinQuoteWidth;
            max = Math.Min(max, Math.Max(UiTokens.OptionsPage.PayoffMinWidth, available));
        }
        return Math.Clamp(width, UiTokens.OptionsPage.PayoffMinWidth, max);
    }

    /// <summary>
    /// 拖动结束/窗口变化时把 payoff 宽度夹到安全范围，保证 T 型报价至少保留
    /// 可读的宽度；否则 18 个数据列会一起被压扁到只剩省略号。
    /// </summary>
    private void ClampOptionTopWidth()
    {
        if (_optionsState.QuoteWidth <= 1
            || OptionTopGrid.Bounds.Width <= 1
            || OptionTopGrid.ColumnDefinitions.Count < 3)
        {
            return;
        }
        var current = OptionTopGrid.ColumnDefinitions[2].ActualWidth;
        if (!double.IsFinite(current) || current <= 1) return;
        var clamped = ClampPayoffWidth(current, OptionTopGrid.Bounds.Width);
        if (Math.Abs(clamped - current) < 0.5) return;
        OptionTopGrid.ColumnDefinitions = new ColumnDefinitions($"*,4,{clamped:0.###}");
    }

    private void CaptureOptionTopWidth()
    {
        if (OptionTopGrid.ColumnDefinitions.Count < 3) return;
        var current = OptionTopGrid.ColumnDefinitions[2].ActualWidth;
        if (!double.IsFinite(current) || current <= 1) return;
        _optionsState.QuoteWidth = ClampPayoffWidth(current, OptionTopGrid.Bounds.Width);
        OptionTopGrid.ColumnDefinitions = new ColumnDefinitions($"*,4,{_optionsState.QuoteWidth:0.###}");
        AppLog.Info("Options", $"payoff width fixed {_optionsState.QuoteWidth:0.#} total={OptionTopGrid.Bounds.Width:0.#}");
    }

    private void QueueOptionsPageStateSave()
    {
        _optionsSaveTimer.Stop();
        _optionsSaveTimer.Start();
    }

    private void SaveOptionsPageState()
    {
        if (OptionPageGrid.Bounds.Width > 1 && OptionPageGrid.RowDefinitions.Count >= 4)
        {
            var top = OptionPageGrid.RowDefinitions[1].ActualHeight;
            var bottom = OptionPageGrid.RowDefinitions[3].ActualHeight;
            if (double.IsFinite(top) && double.IsFinite(bottom) && top + bottom > 1)
                _optionsState.TopRatio = Math.Clamp(top / (top + bottom), 0.25, 0.8);
        }
        if (_optionTopWidthUserResized
            && OptionTopGrid.Bounds.Width > 1
            && OptionTopGrid.ColumnDefinitions.Count >= 3)
        {
            var width = OptionTopGrid.ColumnDefinitions[2].ActualWidth;
            if (double.IsFinite(width) && width > 1)
            {
                _optionsState.QuoteWidth = ClampPayoffWidth(width, OptionTopGrid.Bounds.Width);
            }
        }
        if (OptionChartsGrid.Bounds.Width > 1 && OptionChartsGrid.ColumnDefinitions.Count >= 3)
        {
            var left = OptionChartsGrid.ColumnDefinitions[0].ActualWidth;
            var right = OptionChartsGrid.ColumnDefinitions[2].ActualWidth;
            if (double.IsFinite(left) && double.IsFinite(right) && left + right > 1)
                _optionsState.ChartRatio = Math.Clamp(left / (left + right), 0.25, 0.75);
        }
        AppLog.Info("Options", $"state save quote={_optionsState.QuoteWidth:0.#} quoteActual={OptionTopGrid.ColumnDefinitions[2].ActualWidth:0.#} grid={OptionTopGrid.Bounds.Width:0.#} top={_optionsState.TopRatio:0.###} chart={_optionsState.ChartRatio:0.###}");
        if (_optionsChainLoaded)
        {
            _optionsState.Exchange = OptionExchangeBox.SelectedItem as string;
            _optionsState.Product = OptionProductBox.SelectedItem as string;
            _optionsState.Underlying = (OptionContractBox.SelectedItem as OptionProductDto)?.UnderlyingSymbol;
            _optionsState.SelectedLegs = _payoffLegs
                .Select(leg => new OptionLegState
                {
                    InstrumentId = leg.Row.InstrumentId,
                    IsLong = leg.IsLong,
                    Quantity = leg.Quantity,
                })
                .ToList();
        }
        _optionsState.PeriodIndex = Math.Clamp(OptionChartPeriodBox.SelectedIndex, 0, OptionChartPeriods.Length - 1);
        _optionsState.StrikeRange = OptionStrikeRangeBox.SelectedItem as int? ?? _optionsState.StrikeRange;
        _optionsState.ShowGreeks = OptionShowGreeksBox.IsChecked == true;
        _optionsState.OptionColumns = _optionTQuote.ColumnOrder.ToList();
        _optionsState.HiddenOptionColumns = _optionTQuote.HiddenColumns.ToList();
        _optionsState.CompactRows = _optionTQuote.CompactRows;
        _optionsState.PayoffRange = (double)(OptionPayoffRangeBox.Value ?? 20m);
        _optionsState.PayoffIv = (double)(OptionPayoffIvBox.Value ?? 20m);
        _optionsState.PayoffDays = (double)(OptionPayoffDaysBox.Value ?? 30m);
        _optionsStore.Save(_optionsState);
    }

    private async Task LoadOptionProductsAsync()
    {
        if (_rest is null) return;
        try
        {
            var response = await _rest.GetOptionProductsAsync();
            _optionProducts.Clear();
            _optionProducts.AddRange(response.Products);
            var exchanges = _optionProducts
                .Select(item => item.Exchange)
                .Where(exchange => !string.IsNullOrWhiteSpace(exchange))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(exchange => exchange, StringComparer.Ordinal)
                .ToArray();
            _optionSelectorsUpdating = true;
            OptionExchangeBox.ItemsSource = exchanges;
            var exchangeIndex = Array.FindIndex(exchanges, item =>
                string.Equals(item, _optionsState.Exchange, StringComparison.Ordinal));
            OptionExchangeBox.SelectedIndex = exchangeIndex >= 0 ? exchangeIndex : exchanges.Length > 0 ? 0 : -1;
            _optionSelectorsUpdating = false;
            PopulateOptionProductChoices(load: false);
            PopulateOptionContractChoices(load: false);
            if (OptionContractBox.SelectedItem is OptionProductDto first)
            {
                await LoadOptionChainAsync(first.UnderlyingSymbol);
            }
            OptionStatusText.Text = $"已加载 {response.Products.Count} 个期权品种";
            AppLog.Info("Options", $"loaded {response.Products.Count} option products");
        }
        catch (Exception exception)
        {
            OptionStatusText.Text = "期权品种加载失败";
            AppLog.Warn("Options", "option products unavailable", exception);
        }
    }

    private async void OnOptionTermStructureClick(object? sender, RoutedEventArgs e)
    {
        if (_rest is null || string.IsNullOrWhiteSpace(_optionUnderlying))
        {
            OptionStatusText.Text = "请先加载期权链";
            return;
        }
        try
        {
            await OptionTermStructureWindow.ShowAsync(
                this, _rest, _optionUnderlying, _optionSpot);
        }
        catch (Exception exception)
        {
            OptionStatusText.Text = "期限结构打开失败";
            AppLog.Warn("Options", "term structure window failed", exception);
        }
    }

    private async Task LoadOptionChainAsync(string underlying)
    {
        if (_rest is null || string.IsNullOrWhiteSpace(underlying)) return;
        OptionStatusText.Text = "加载期权链...";
        try
        {
            var chain = await _rest.GetOptionChainAsync(underlying);
            var seed = chain.Calls.Concat(chain.Puts)
                .Where(item => item.Quote is not null)
                .GroupBy(item => item.InstrumentId)
                .ToDictionary(group => group.Key, group => group.First().Quote!);
            _quoteBook.Apply(seed);
            var expiry = chain.Calls.Concat(chain.Puts)
                .Select(item => item.ExpireDatetime)
                .Where(value => value is > 0)
                .DefaultIfEmpty(null)
                .Min();
            var calls = chain.Calls
                .Where(item => expiry is null || item.ExpireDatetime == expiry)
                .GroupBy(item => item.InstrumentId)
                .Select(group => group.First())
                .ToList();
            var puts = chain.Puts
                .Where(item => expiry is null || item.ExpireDatetime == expiry)
                .GroupBy(item => item.InstrumentId)
                .Select(group => group.First())
                .ToList();
            var strikes = calls.Select(item => item.StrikePrice ?? 0)
                .Concat(puts.Select(item => item.StrikePrice ?? 0))
                .Where(value => value > 0)
                .Distinct()
                .OrderBy(value => value)
                .ToList();
            var spot = chain.UnderlyingQuote?.LastPrice;
            var center = spot is > 0
                ? spot.Value
                : strikes.Count == 0 ? 0 : strikes[strikes.Count / 2];
            var strikeRange = Math.Clamp(_optionsState.StrikeRange, 10, 120);
            var selectedStrikes = strikes
                .OrderBy(value => Math.Abs(value - center))
                .Take(strikeRange)
                .ToHashSet();
            calls = calls.Where(item => selectedStrikes.Contains(item.StrikePrice ?? 0)).ToList();
            puts = puts.Where(item => selectedStrikes.Contains(item.StrikePrice ?? 0)).ToList();

            _callRows.Clear();
            foreach (var item in calls) _callRows.Add(ToOptionRow(item));
            _putRows.Clear();
            foreach (var item in puts) _putRows.Add(ToOptionRow(item));
            _optionSymbols.Clear();
            foreach (var item in calls.Concat(puts)) _optionSymbols.Add(item.InstrumentId);
            if (spot is > 0)
            {
                try
                {
                    var analytics = await _rest.GetOptionAnalyticsAsync(underlying, spot);
                    var byId = analytics.Rows
                        .GroupBy(row => row.InstrumentId)
                        .ToDictionary(group => group.Key, group => group.First());
                    foreach (var row in _callRows.Concat(_putRows))
                    {
                        row.SetAnalytics(byId.GetValueOrDefault(row.InstrumentId));
                    }
                }
                catch (Exception analyticsException)
                {
                    AppLog.Warn("Options", $"analytics {underlying} unavailable", analyticsException);
                }
            }
            _optionTQuote.SetChain(_callRows, _putRows, center);
            if (!string.Equals(_optionUnderlying, underlying, StringComparison.Ordinal))
            {
                RestorePayoffLegsFromState(underlying);
            }
            _optionUnderlying = underlying;
            _optionSpot = LookupQuote(underlying)?.LastPrice
                          ?? chain.UnderlyingQuote?.LastPrice
                          ?? 0;
            if (_optionSpot <= 0)
            {
                var strikesForSpot = calls.Select(item => item.StrikePrice ?? 0)
                    .Concat(puts.Select(item => item.StrikePrice ?? 0))
                    .Where(value => value > 0)
                    .OrderBy(value => value)
                    .ToArray();
                if (strikesForSpot.Length > 0)
                {
                    _optionSpot = strikesForSpot[strikesForSpot.Length / 2];
                }
            }
            _optionTQuote.SetSelected(_payoffLegs.Select(
                leg => new OptionLegSelection(leg.Row.InstrumentId, leg.IsLong)));
            UpdatePayoff();
            _ = LoadUnderlyingChartAsync();
            if (_optionChartSymbol is null)
            {
                var atm = calls
                    .Where(item => item.StrikePrice is > 0)
                    .OrderBy(item => Math.Abs((item.StrikePrice ?? 0) - _optionSpot))
                    .FirstOrDefault();
                if (atm is not null) SelectOptionForChart(atm.InstrumentId);
            }
            UpdateStreamSubscription();
            UpdateOptionQuotes();
            OptionStatusText.Text =
                $"{underlying} · CALL {_callRows.Count} / PUT {_putRows.Count} · "
                + $"到期 {ContractRow.FormatExpire(expiry)} · 最近 {selectedStrikes.Count} 档行权价/订阅"
                + (spot is > 0 ? $" · 标的 {spot.Value:F2}" : "");
            AppLog.Info(
                "Options",
                $"chain {underlying} calls={_callRows.Count} puts={_putRows.Count} "
                + $"subscribed={_optionSymbols.Count} expiry={expiry}");
            _optionsChainLoaded = true;
            SaveOptionsPageState();
        }
        catch (Exception exception)
        {
            _callRows.Clear();
            _putRows.Clear();
            OptionStatusText.Text = "期权链加载失败";
            AppLog.Warn("Options", $"chain {underlying} unavailable", exception);
        }
    }

    private OptionRow ToOptionRow(OptionChainItemDto item)
    {
        var row = new OptionRow(
            item.InstrumentId,
            item.StrikePrice ?? 0,
            Math.Clamp(item.PriceDecs ?? 1, 0, 4));
        row.Update(LookupQuote(item.InstrumentId));
        return row;
    }

    private void UpdateOptionQuotes()
    {
        _optionTQuote.UpdateQuotes(LookupQuote);
    }


    private void SelectOptionForChart(string symbol)
    {
        _optionChartSymbol = symbol;
        _ = LoadOptionPanelChartAsync(optionSide: true);
    }

    /// <summary>
    /// 首次加载/切换标的时恢复上次勾选的组合；只恢复与当前标的一致且仍存在于
    /// 新期权链里的腿，避免把旧标的或已到期合约带进收益曲线。
    /// </summary>
    private void RestorePayoffLegsFromState(string underlying)
    {
        _payoffLegs.Clear();
        if (!string.Equals(_optionsState.Underlying, underlying, StringComparison.Ordinal)
            || _optionsState.SelectedLegs is not { Count: > 0 } savedLegs)
        {
            RebuildPayoffLegChips();
            return;
        }
        var rows = _callRows.Concat(_putRows)
            .GroupBy(row => row.InstrumentId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var callIds = _callRows.Select(row => row.InstrumentId).ToHashSet(StringComparer.Ordinal);
        foreach (var saved in savedLegs)
        {
            if (!rows.TryGetValue(saved.InstrumentId, out var row)) continue;
            _payoffLegs.Add(new PayoffLeg(
                row,
                callIds.Contains(row.InstrumentId),
                saved.IsLong,
                saved.Quantity));
        }
        RebuildPayoffLegChips();
        AppLog.Info(
            "Options",
            $"restore combo underlying={underlying} saved={savedLegs.Count} restored={_payoffLegs.Count}");
    }

    private void TogglePayoffLeg(OptionRow row, bool isCall, bool isLong, bool selected)
    {
        _payoffLegs.RemoveAll(leg => leg.Row.InstrumentId == row.InstrumentId);
        if (selected) _payoffLegs.Add(new PayoffLeg(row, isCall, isLong));
        RebuildPayoffLegChips();
        UpdatePayoff();
    }

    /// <summary>重建收益曲线下方的每条腿数量控件。</summary>
    private void RebuildPayoffLegChips()
    {
        _rebuildingPayoffLegs = true;
        OptionPayoffLegsPanel.Children.Clear();
        foreach (var leg in _payoffLegs.ToArray())
        {
            var label = new TextBlock
            {
                Text = $"{(leg.IsLong ? "买" : "卖")}{(leg.IsCall ? "C" : "P")} {leg.Row.Strike:0.###}",
                FontSize = UiTokens.Fonts.Caption,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                Foreground = leg.IsCall ? AppTheme.Up : AppTheme.Down,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var quantity = new NumericUpDown
            {
                Value = leg.Quantity,
                Minimum = 1,
                Maximum = 999,
                Increment = 1,
                FormatString = "0",
                ShowButtonSpinner = false,
                Width = 56,
                Height = 24,
                FontSize = UiTokens.Fonts.Caption,
                VerticalAlignment = VerticalAlignment.Center,
            };
            quantity.ValueChanged += (_, _) =>
            {
                if (_rebuildingPayoffLegs) return;
                leg.Quantity = (int)(quantity.Value ?? 1);
                UpdatePayoff();
            };
            var remove = new Button
            {
                Content = "×",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                FontSize = UiTokens.Fonts.Caption,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(remove, "移除该腿");
            remove.Click += (_, _) =>
            {
                _payoffLegs.Remove(leg);
                RebuildPayoffLegChips();
                UpdatePayoff();
            };
            var content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 4,
                Children = { label, quantity, remove },
            };
            var chip = new Border
            {
                Background = AppTheme.PanelAlt,
                BorderBrush = AppTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new Avalonia.CornerRadius(3),
                Padding = new Thickness(5, 1),
                Child = content,
            };
            OptionPayoffLegsPanel.Children.Add(chip);
        }
        OptionPayoffLegsScroll.IsVisible = _payoffLegs.Count > 0;
        _rebuildingPayoffLegs = false;
        _optionTQuote.SetSelected(_payoffLegs.Select(
            leg => new OptionLegSelection(leg.Row.InstrumentId, leg.IsLong)));
    }

    private void OnOptionPayoffParameterChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        UpdatePayoff();
        QueueOptionsPageStateSave();
    }

    private void UpdatePayoff()
    {
        _payoff.SetData(
            _payoffLegs,
            _optionSpot,
            (double)(OptionPayoffRangeBox.Value ?? 20m),
            (double)(OptionPayoffIvBox.Value ?? 20m),
            (double)(OptionPayoffDaysBox.Value ?? 30m));
        OptionPayoffTitle.Text = $"到期收益 · {_payoffLegs.Count} 条腿";
        var lots = _payoffLegs.Sum(leg => leg.Quantity);
        OptionPayoffStats.Text = _payoffLegs.Count == 0
            ? "勾选买入/卖出合约查看收益曲线"
            : $"标的 {_optionSpot:F2} · 乘数 10 · 组合 {_payoffLegs.Count} 条腿 / {lots} 手";
        var allLong = _payoffLegs.Count > 0 && _payoffLegs.All(leg => leg.IsLong);
        OptionComboBuyButton.Content = _payoffLegs.Count > 0 && !allLong
            ? "一键建仓"
            : "一键买入";
        OptionComboBuyButton.IsEnabled =
            _payoffLegs.Count > 0 && _trading is not null && !_comboOrdering;
        if (_optionsChainLoaded) QueueOptionsPageStateSave();
    }

    /// <summary>
    /// 一键组合报单：按腿的买/卖方向以对价报开仓；先整体规划，缺交易所/盘口时不下任何单。
    /// 各腿独立成交，结果如实汇总，不把部分成功当全部成功。
    /// </summary>
    private async void OnOptionComboBuyClick(object? sender, RoutedEventArgs e)
    {
        if (_comboOrdering) return;
        var legs = _payoffLegs
            .Select(leg => new OptionComboLeg(leg.Row.InstrumentId, leg.IsLong, leg.Quantity))
            .ToArray();
        var plan = OptionComboOrderPlanner.Build(
            legs,
            LookupQuote,
            instrumentId => _catalog?.Find(instrumentId)?.ExchangeId);
        if (plan.Error is not null)
        {
            OptionStatusText.Text = plan.Error;
            return;
        }
        _comboOrdering = true;
        UpdatePayoff();
        var succeeded = 0;
        var failures = new List<string>();
        try
        {
            foreach (var order in plan.Orders)
            {
                var (success, message) = await SubmitOrderRequestCoreAsync(order);
                if (success) succeeded++;
                else failures.Add($"{order.InstrumentId}: {message}");
            }
            var allBuy = plan.Orders.All(order => order.Direction == "BUY");
            OptionStatusText.Text = failures.Count == 0
                ? $"组合{(allBuy ? "买入" : "建仓")}已报 {succeeded} 笔"
                : $"组合报单 {succeeded}/{plan.Orders.Count} 成功；"
                  + string.Join("；", failures.Take(2));
            AppLog.Info(
                "Trading",
                $"combo orders {succeeded}/{plan.Orders.Count} legs={legs.Length} "
                + $"allBuy={allBuy} failures={failures.Count}");
        }
        finally
        {
            _comboOrdering = false;
            UpdatePayoff();
        }
    }

    private void OnOptionChartPeriodChanged(object? sender, SelectionChangedEventArgs e)
    {
        _ = LoadOptionPanelChartAsync(optionSide: true);
        _ = LoadOptionPanelChartAsync(optionSide: false);
        QueueOptionsPageStateSave();
    }

    private Task LoadUnderlyingChartAsync() => LoadOptionPanelChartAsync(optionSide: false);

    private async Task LoadOptionPanelChartAsync(bool optionSide)
    {
        if (_marketData is null) return;
        var symbol = optionSide ? _optionChartSymbol ?? "" : _optionUnderlying;
        if (string.IsNullOrWhiteSpace(symbol)) return;
        var index = Math.Clamp(OptionChartPeriodBox.SelectedIndex, 0, OptionChartPeriods.Length - 1);
        var (period, duration) = OptionChartPeriods[index];
        var chart = optionSide ? OptionChart : UnderlyingChart;
        var title = optionSide ? OptionChartTitle : UnderlyingChartTitle;
        var generation = optionSide
            ? Interlocked.Increment(ref _optionChartGeneration)
            : Interlocked.Increment(ref _underlyingChartGeneration);
        title.Text = $"{symbol} · {period} · 加载中";
        try
        {
            var result = await _marketData.GetKlineAsync(symbol, duration, 1_000, width: 1_000);
            if (optionSide)
            {
                if (generation != Volatile.Read(ref _optionChartGeneration)) return;
            }
            else if (generation != Volatile.Read(ref _underlyingChartGeneration)) return;
            var bars = result.Bars.Select(ToBar).ToArray();
            var baseScene = BuildScene(symbol, period, bars, duration);
            var plainScene = new ChartScene
            {
                Symbol = baseScene.Symbol,
                PeriodLabel = baseScene.PeriodLabel,
                PeriodNs = baseScene.PeriodNs,
                PriceDecimals = baseScene.PriceDecimals,
                Bars = baseScene.Bars,
                Panes =
                [
                    new ChartPane("main", "K线", ChartPaneKind.Main, 4.2),
                    new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1.1),
                ],
                Series = [],
            };
            chart.InitialVisibleBars = 180;
            chart.SetScene(plainScene, fit: true);
            title.Text = $"{symbol} · {period} · {bars.Length} bars";
        }
        catch (Exception exception)
        {
            title.Text = $"{symbol} · {period} · 加载失败";
            AppLog.Warn("Options", $"kline {symbol} {period} failed", exception);
        }
    }

}
