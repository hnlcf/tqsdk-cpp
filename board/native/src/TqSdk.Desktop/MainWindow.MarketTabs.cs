using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 主窗口的“合约列表 / 期权”标签页逻辑。拆成 partial 文件，避免 MainWindow
/// 继续膨胀；字段仍由主窗口共享（catalog/rest/quote stream）。
/// </summary>
public partial class MainWindow
{
    private readonly ObservableCollection<ContractRow> _contractRows = [];
    private readonly ObservableCollection<OptionRow> _callRows = [];
    private readonly ObservableCollection<OptionRow> _putRows = [];
    private readonly OptionTQuoteControl _optionTQuote;
    private readonly HashSet<string> _optionSymbols = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _contractSearchTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(120),
    };

    private void OnContractSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _contractSearchTimer.Stop();
        _contractSearchTimer.Start();
    }

    private void RefreshContractList(string query)
    {
        if (_catalog is not { IsReady: true }) return;
        IReadOnlyList<InstrumentDto> items = string.IsNullOrWhiteSpace(query)
            ? _catalog.All
            : _catalog.Search(query, 5_000).Select(result => result.Instrument).ToList();
        _contractRows.Clear();
        foreach (var instrument in items)
        {
            _contractRows.Add(ContractRow.From(
                instrument,
                LookupQuote(instrument.InstrumentId),
                instrument.PriceDecs ?? 1));
        }
        ContractCountText.Text = $"{items.Count:N0} 个合约";
    }

    private void OnContractTableDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ContractTable.SelectedItem is not ContractRow row) return;
        MainTabs.SelectedIndex = 0;
        _ = OpenSymbolAsync(row.InstrumentId, row.Name);
    }

    private async void OnOptionProductChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (OptionProductBox.SelectedItem is not OptionProductDto product) return;
        await LoadOptionChainAsync(product.UnderlyingSymbol);
    }

    private async Task LoadOptionProductsAsync()
    {
        if (_rest is null) return;
        try
        {
            var response = await _rest.GetOptionProductsAsync();
            OptionProductBox.ItemsSource = response.Products;
            if (response.Products.Count > 0) OptionProductBox.SelectedIndex = 0;
            OptionStatusText.Text = $"已加载 {response.Products.Count} 个期权品种";
            AppLog.Info("Options", $"loaded {response.Products.Count} option products");
        }
        catch (Exception exception)
        {
            OptionStatusText.Text = "期权品种加载失败";
            AppLog.Warn("Options", "option products unavailable", exception);
        }
    }

    private async Task LoadOptionChainAsync(string underlying)
    {
        if (_rest is null || string.IsNullOrWhiteSpace(underlying)) return;
        OptionStatusText.Text = "加载期权链...";
        try
        {
            var chain = await _rest.GetOptionChainAsync(underlying);
            if (_stream is not null)
            {
                var seed = chain.Calls.Concat(chain.Puts)
                    .Where(item => item.Quote is not null)
                    .GroupBy(item => item.InstrumentId)
                    .ToDictionary(group => group.Key, group => group.First().Quote!);
                _stream.Quotes.Apply(seed);
            }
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
            var selectedStrikes = strikes
                .OrderBy(value => Math.Abs(value - center))
                .Take(60)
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
            _optionTQuote.SetChain(_callRows, _putRows);
            UpdateStreamSubscription();
            UpdateOptionQuotes();
            OptionStatusText.Text =
                $"{underlying} · CALL {_callRows.Count} / PUT {_putRows.Count} · "
                + $"到期 {ContractRow.FormatExpire(expiry)} · 最近 {selectedStrikes.Count} 档行权价"
                + (spot is > 0 ? $" · 标的 {spot.Value:F2}" : "");
            AppLog.Info(
                "Options",
                $"chain {underlying} calls={_callRows.Count} puts={_putRows.Count} "
                + $"subscribed={_optionSymbols.Count} expiry={expiry}");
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

}
