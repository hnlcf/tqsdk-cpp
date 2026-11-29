using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>合约列表页的一行；把协议字段格式化成 UI 文案，避免在 XAML 里做时间/类型转换。</summary>
internal sealed record ContractRow(
    string InstrumentId,
    string Name,
    string ExchangeId,
    string ProductName,
    string ClassText,
    string ExpireText,
    string LastText,
    string OpenInterestText,
    string MarginRateText,
    InstrumentDto Instrument)
{
    /// <summary>数值排序键；显示仍使用格式化文本，空值为 null 排在最后。</summary>
    public double? LastSort { get; init; }
    public double? OpenInterestSort { get; init; }
    public double? MarginRateSort { get; init; }

    public static ContractRow From(InstrumentDto instrument, QuoteSnapshot? quote, int decimals)
    {
        var lastValue = quote?.LastPrice is > 0
            ? quote.LastPrice
            : instrument.LastPrice is > 0
                ? instrument.LastPrice
                : null;
        var last = lastValue is > 0
            ? lastValue.Value.ToString("F" + Math.Clamp(decimals, 0, 4), CultureInfo.InvariantCulture)
            : "--";
        var openInterestValue = quote?.OpenInterest is > 0
            ? quote.OpenInterest
            : instrument.OpenInterest is > 0
                ? instrument.OpenInterest
                : null;
        var openInterest = openInterestValue is > 0
            ? openInterestValue.Value.ToString("N0", CultureInfo.InvariantCulture)
            : "--";
        return new ContractRow(
            instrument.InstrumentId,
            instrument.Name,
            instrument.ExchangeId,
            instrument.ProductName,
            instrument.ClassName switch
            {
                "FUTURE" => "期货",
                "OPTION" => "期权",
                "SPREAD" => "套利",
                _ => instrument.ClassName,
            },
            FormatExpire(instrument.ExpireDatetime),
            last,
            openInterest,
            instrument.MarginRate is > 0 ? FormatPercent(instrument.MarginRate.Value) : "--",
            instrument)
        {
            LastSort = lastValue,
            OpenInterestSort = openInterestValue,
            MarginRateSort = instrument.MarginRate is > 0 ? instrument.MarginRate : null,
        };
    }

    internal static string FormatPercent(double value) =>
        (value * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%";

    internal static string FormatExpire(double? value)
    {
        if (value is not > 0) return "--";
        var seconds = value.Value > 100_000_000_000 ? value.Value / 1000 : value.Value;
        return DateTimeOffset.FromUnixTimeSeconds((long)seconds)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("yyyy-MM-dd");
    }
}

/// <summary>
/// 期权链行。行情值会随 node WS 更新，因此使用 INotifyPropertyChanged；
/// 只有选中品种的近期合约会加入订阅，避免一次订阅全部 25k 期权。
/// </summary>
internal sealed class OptionRow : INotifyPropertyChanged
{
    private string _last = "--";
    private string _bid = "--";
    private string _ask = "--";
    private string _change = "";
    private string _volume = "--";
    private string _openInterest = "--";
    private string _iv = "--";
    private string _delta = "--";
    private string _gamma = "--";
    private string _theta = "--";
    private string _vega = "--";
    private IBrush _tone = AppTheme.Muted;

    public OptionRow(string instrumentId, double strike, int decimals)
    {
        InstrumentId = instrumentId;
        Strike = strike;
        Decimals = Math.Clamp(decimals, 0, 4);
    }

    public string InstrumentId { get; }
    public double Strike { get; }
    public int Decimals { get; }
    public string Last { get => _last; private set => Set(ref _last, value); }
    public string Bid { get => _bid; private set => Set(ref _bid, value); }
    public string Ask { get => _ask; private set => Set(ref _ask, value); }
    public string Change { get => _change; private set => Set(ref _change, value); }
    public string Volume { get => _volume; private set => Set(ref _volume, value); }
    public string OpenInterest { get => _openInterest; private set => Set(ref _openInterest, value); }
    public string Iv { get => _iv; private set => Set(ref _iv, value); }
    public string Delta { get => _delta; private set => Set(ref _delta, value); }
    public string Gamma { get => _gamma; private set => Set(ref _gamma, value); }
    public string Theta { get => _theta; private set => Set(ref _theta, value); }
    public string Vega { get => _vega; private set => Set(ref _vega, value); }
    public IBrush Tone { get => _tone; private set => Set(ref _tone, value); }

    public void Update(QuoteSnapshot? quote)
    {
        Last = Format(quote?.LastPrice);
        Bid = Format(quote?.BidPrice1);
        Ask = Format(quote?.AskPrice1);
        Volume = quote?.Volume is > 0 ? quote.Volume.Value.ToString("N0", CultureInfo.InvariantCulture) : "--";
        OpenInterest = quote?.OpenInterest is > 0 ? quote.OpenInterest.Value.ToString("N0", CultureInfo.InvariantCulture) : "--";
        var previous = quote?.PreSettlement ?? quote?.PreClose;
        if (quote?.LastPrice is > 0 && previous is > 0)
        {
            var delta = quote.LastPrice.Value - previous.Value;
            Change = (delta / previous.Value * 100).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%";
            Tone = delta switch
            {
                > 0 => AppTheme.Up,
                < 0 => AppTheme.Down,
                _ => AppTheme.Muted,
            };
        }
        else
        {
            Change = "";
            Tone = AppTheme.Muted;
        }
    }

    public void SetAnalytics(OptionAnalyticsRowDto? analytics)
    {
        Iv = analytics?.ImpliedVolatility is > 0
            ? ContractRow.FormatPercent(analytics.ImpliedVolatility.Value)
            : "--";
        Delta = analytics?.Greeks?.Delta is { } delta
            ? delta.ToString("0.000", CultureInfo.InvariantCulture)
            : "--";
        Gamma = analytics?.Greeks?.Gamma is { } gamma
            ? gamma.ToString("0.000", CultureInfo.InvariantCulture)
            : "--";
        Theta = analytics?.Greeks?.Theta is { } theta
            ? theta.ToString("0.000", CultureInfo.InvariantCulture)
            : "--";
        Vega = analytics?.Greeks?.Vega is { } vega
            ? vega.ToString("0.0", CultureInfo.InvariantCulture)
            : "--";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private string Format(double? value) =>
        value is > 0 ? value.Value.ToString("F" + Decimals, CultureInfo.InvariantCulture) : "--";

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
