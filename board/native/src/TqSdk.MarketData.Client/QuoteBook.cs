using System.Collections.Concurrent;
using TqSdk.Contracts;

namespace TqSdk.MarketData.Client;

public sealed class QuoteState
{
    private readonly object _gate = new();

    public string Symbol { get; }
    public string? DateTime { get; private set; }
    public double? LastPrice { get; private set; }
    public double? BidPrice1 { get; private set; }
    public double? AskPrice1 { get; private set; }
    public long? BidVolume1 { get; private set; }
    public long? AskVolume1 { get; private set; }
    public long? Volume { get; private set; }
    public double? OpenInterest { get; private set; }
    public double? Open { get; private set; }
    public double? High { get; private set; }
    public double? Low { get; private set; }
    public double? PreClose { get; private set; }
    public double? PreSettlement { get; private set; }
    public double? UpperLimit { get; private set; }
    public double? LowerLimit { get; private set; }
    public double? PriceTick { get; private set; }
    public int? PriceDecs { get; private set; }
    public double? VolumeMultiple { get; private set; }
    public string? InstrumentName { get; private set; }

    public QuoteState(string symbol)
    {
        Symbol = symbol;
    }

    /// <summary>Explicit null is ignored, matching the web client's field merge.</summary>
    public void Apply(QuoteDto quote)
    {
        lock (_gate)
        {
            DateTime = quote.DateTime ?? DateTime;
            LastPrice = quote.LastPrice ?? LastPrice;
            BidPrice1 = quote.BidPrice1 ?? BidPrice1;
            AskPrice1 = quote.AskPrice1 ?? AskPrice1;
            BidVolume1 = quote.BidVolume1 ?? BidVolume1;
            AskVolume1 = quote.AskVolume1 ?? AskVolume1;
            Volume = quote.Volume ?? Volume;
            OpenInterest = quote.OpenInterest ?? OpenInterest;
            Open = quote.Open ?? Open;
            High = quote.High ?? High;
            Low = quote.Low ?? Low;
            PreClose = quote.PreClose ?? PreClose;
            PreSettlement = quote.PreSettlement ?? PreSettlement;
            UpperLimit = quote.UpperLimit ?? UpperLimit;
            LowerLimit = quote.LowerLimit ?? LowerLimit;
            PriceTick = quote.PriceTick ?? PriceTick;
            PriceDecs = quote.PriceDecs ?? PriceDecs;
            VolumeMultiple = quote.VolumeMultiple ?? VolumeMultiple;
            InstrumentName = quote.InstrumentName ?? InstrumentName;
        }
    }

    public QuoteSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new QuoteSnapshot(
                Symbol,
                DateTime,
                LastPrice,
                BidPrice1,
                AskPrice1,
                BidVolume1,
                AskVolume1,
                Volume,
                OpenInterest,
                Open,
                High,
                Low,
                PreClose,
                PreSettlement,
                UpperLimit,
                LowerLimit,
                PriceTick,
                PriceDecs,
                VolumeMultiple,
                InstrumentName);
        }
    }
}

public sealed record QuoteSnapshot(
    string Symbol,
    string? DateTime,
    double? LastPrice,
    double? BidPrice1,
    double? AskPrice1,
    long? BidVolume1,
    long? AskVolume1,
    long? Volume,
    double? OpenInterest,
    double? Open,
    double? High,
    double? Low,
    double? PreClose,
    double? PreSettlement,
    double? UpperLimit,
    double? LowerLimit,
    double? PriceTick,
    int? PriceDecs,
    double? VolumeMultiple,
    string? InstrumentName);

public sealed class QuoteBook
{
    private readonly ConcurrentDictionary<string, QuoteState> _quotes =
        new(StringComparer.Ordinal);

    public void Apply(string symbol, QuoteDto quote)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return;
        _quotes.GetOrAdd(symbol, static key => new QuoteState(key)).Apply(quote);
    }

    public void Apply(IReadOnlyDictionary<string, QuoteDto> quotes)
    {
        foreach (var (symbol, quote) in quotes)
        {
            Apply(symbol, quote);
        }
    }

    public bool TryGet(string symbol, out QuoteSnapshot? snapshot)
    {
        if (_quotes.TryGetValue(symbol, out var state))
        {
            snapshot = state.Snapshot();
            return true;
        }
        snapshot = null;
        return false;
    }

    public IReadOnlyDictionary<string, QuoteSnapshot> Snapshot()
    {
        var result = new Dictionary<string, QuoteSnapshot>(_quotes.Count, StringComparer.Ordinal);
        foreach (var (symbol, state) in _quotes)
        {
            result[symbol] = state.Snapshot();
        }
        return result;
    }

    public void Clear() => _quotes.Clear();
}
