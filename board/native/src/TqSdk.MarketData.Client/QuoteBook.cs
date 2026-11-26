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
    public double? BidPrice2 { get; private set; }
    public double? AskPrice2 { get; private set; }
    public double? BidPrice3 { get; private set; }
    public double? AskPrice3 { get; private set; }
    public double? BidPrice4 { get; private set; }
    public double? AskPrice4 { get; private set; }
    public double? BidPrice5 { get; private set; }
    public double? AskPrice5 { get; private set; }
    public long? BidVolume1 { get; private set; }
    public long? AskVolume1 { get; private set; }
    public long? BidVolume2 { get; private set; }
    public long? AskVolume2 { get; private set; }
    public long? BidVolume3 { get; private set; }
    public long? AskVolume3 { get; private set; }
    public long? BidVolume4 { get; private set; }
    public long? AskVolume4 { get; private set; }
    public long? BidVolume5 { get; private set; }
    public long? AskVolume5 { get; private set; }
    public long? Volume { get; private set; }
    public double? OpenInterest { get; private set; }
    public double? PreOpenInterest { get; private set; }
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
            BidPrice2 = quote.BidPrice2 ?? BidPrice2;
            AskPrice2 = quote.AskPrice2 ?? AskPrice2;
            BidPrice3 = quote.BidPrice3 ?? BidPrice3;
            AskPrice3 = quote.AskPrice3 ?? AskPrice3;
            BidPrice4 = quote.BidPrice4 ?? BidPrice4;
            AskPrice4 = quote.AskPrice4 ?? AskPrice4;
            BidPrice5 = quote.BidPrice5 ?? BidPrice5;
            AskPrice5 = quote.AskPrice5 ?? AskPrice5;
            BidVolume1 = quote.BidVolume1 ?? BidVolume1;
            AskVolume1 = quote.AskVolume1 ?? AskVolume1;
            BidVolume2 = quote.BidVolume2 ?? BidVolume2;
            AskVolume2 = quote.AskVolume2 ?? AskVolume2;
            BidVolume3 = quote.BidVolume3 ?? BidVolume3;
            AskVolume3 = quote.AskVolume3 ?? AskVolume3;
            BidVolume4 = quote.BidVolume4 ?? BidVolume4;
            AskVolume4 = quote.AskVolume4 ?? AskVolume4;
            BidVolume5 = quote.BidVolume5 ?? BidVolume5;
            AskVolume5 = quote.AskVolume5 ?? AskVolume5;
            Volume = quote.Volume ?? Volume;
            OpenInterest = quote.OpenInterest ?? OpenInterest;
            PreOpenInterest = quote.PreOpenInterest ?? PreOpenInterest;
            Open = quote.Open ?? Open;
            High = quote.Highest ?? High;
            Low = quote.Lowest ?? Low;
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
            return new QuoteSnapshot
            {
                Symbol = Symbol,
                DateTime = DateTime,
                LastPrice = LastPrice,
                BidPrice1 = BidPrice1,
                AskPrice1 = AskPrice1,
                BidPrice2 = BidPrice2,
                AskPrice2 = AskPrice2,
                BidPrice3 = BidPrice3,
                AskPrice3 = AskPrice3,
                BidPrice4 = BidPrice4,
                AskPrice4 = AskPrice4,
                BidPrice5 = BidPrice5,
                AskPrice5 = AskPrice5,
                BidVolume1 = BidVolume1,
                AskVolume1 = AskVolume1,
                BidVolume2 = BidVolume2,
                AskVolume2 = AskVolume2,
                BidVolume3 = BidVolume3,
                AskVolume3 = AskVolume3,
                BidVolume4 = BidVolume4,
                AskVolume4 = AskVolume4,
                BidVolume5 = BidVolume5,
                AskVolume5 = AskVolume5,
                Volume = Volume,
                OpenInterest = OpenInterest,
                PreOpenInterest = PreOpenInterest,
                Open = Open,
                High = High,
                Low = Low,
                PreClose = PreClose,
                PreSettlement = PreSettlement,
                UpperLimit = UpperLimit,
                LowerLimit = LowerLimit,
                PriceTick = PriceTick,
                PriceDecs = PriceDecs,
                VolumeMultiple = VolumeMultiple,
                InstrumentName = InstrumentName,
            };
        }
    }
}

public sealed record QuoteSnapshot
{
    public string Symbol { get; init; } = "";
    public string? DateTime { get; init; }
    public double? LastPrice { get; init; }
    public double? BidPrice1 { get; init; }
    public double? AskPrice1 { get; init; }
    public double? BidPrice2 { get; init; }
    public double? AskPrice2 { get; init; }
    public double? BidPrice3 { get; init; }
    public double? AskPrice3 { get; init; }
    public double? BidPrice4 { get; init; }
    public double? AskPrice4 { get; init; }
    public double? BidPrice5 { get; init; }
    public double? AskPrice5 { get; init; }
    public long? BidVolume1 { get; init; }
    public long? AskVolume1 { get; init; }
    public long? BidVolume2 { get; init; }
    public long? AskVolume2 { get; init; }
    public long? BidVolume3 { get; init; }
    public long? AskVolume3 { get; init; }
    public long? BidVolume4 { get; init; }
    public long? AskVolume4 { get; init; }
    public long? BidVolume5 { get; init; }
    public long? AskVolume5 { get; init; }
    public long? Volume { get; init; }
    public double? OpenInterest { get; init; }
    public double? PreOpenInterest { get; init; }
    public double? Open { get; init; }
    public double? High { get; init; }
    public double? Low { get; init; }
    public double? PreClose { get; init; }
    public double? PreSettlement { get; init; }
    public double? UpperLimit { get; init; }
    public double? LowerLimit { get; init; }
    public double? PriceTick { get; init; }
    public int? PriceDecs { get; init; }
    public double? VolumeMultiple { get; init; }
    public string? InstrumentName { get; init; }
}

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
