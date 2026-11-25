using TqSdk.Catalog;
using TqSdk.Contracts;

namespace TqSdk.Catalog.Tests;

public sealed class InstrumentSearchIndexTests
{
    private static readonly InstrumentDto[] Instruments =
    [
        Instrument("SHFE.rb2701", "SHFE", "rb2701", "螺纹钢2701", "rb", "螺纹钢", "FUTURE"),
        Instrument("SHFE.rb2702", "SHFE", "rb2702", "螺纹钢2702", "rb", "螺纹钢", "FUTURE"),
        Instrument("DCE.m2701", "DCE", "m2701", "豆粕2701", "m", "豆粕", "FUTURE"),
        Instrument("CZCE.SA701", "CZCE", "SA701", "纯碱701", "SA", "纯碱", "FUTURE"),
        Instrument("CFFEX.IC2612", "CFFEX", "IC2612", "中证2612", "IC", "中证", "FUTURE"),
        Instrument("SHFE.rb2701C3800", "SHFE", "rb2701C3800", "螺纹钢2701购3800", "rb", "螺纹钢", "OPTION"),
        Instrument("SHFE.rb2612", "SHFE", "rb2612", "螺纹钢2612", "rb", "螺纹钢", "FUTURE", expired: true),
    ];

    private static readonly InstrumentSearchIndex Index = InstrumentSearchIndex.Build(Instruments);

    [Fact]
    public void ExactInstrumentWins()
    {
        var results = Index.Search("SHFE.rb2701");
        Assert.NotEmpty(results);
        Assert.Equal("SHFE.rb2701", results[0].Instrument.InstrumentId);
        Assert.Equal("instrument_id", results[0].MatchedField);
    }

    [Fact]
    public void ContractCodePrefixAndProductPrefixWork()
    {
        Assert.Equal("SHFE.rb2701", Index.Search("rb2701").First().Instrument.InstrumentId);
        Assert.Contains(Index.Search("rb"), result => result.Instrument.InstrumentId == "SHFE.rb2702");
        Assert.Contains(Index.Search("m27"), result => result.Instrument.InstrumentId == "DCE.m2701");
    }

    [Fact]
    public void ChineseNameAndPinyinAreSearchable()
    {
        Assert.Equal("SHFE.rb2701", Index.Search("螺纹钢2701").First().Instrument.InstrumentId);
        Assert.Equal("SHFE.rb2701", Index.Search("lwg2701").First().Instrument.InstrumentId);
        Assert.Equal("SHFE.rb2701", Index.Search("luowengang2701").First().Instrument.InstrumentId);
        Assert.Contains(Index.Search("纯碱"), result => result.Instrument.InstrumentId == "CZCE.SA701");
    }

    [Fact]
    public void ProductAliasSupportsShortAndFullPinyin()
    {
        var index = InstrumentSearchIndex.Build(
        [
            Instrument("SHFE.rb2701", "SHFE", "rb2701", "螺纹2701", "rb", "螺纹", "FUTURE"),
        ]);

        Assert.Equal("SHFE.rb2701", index.Search("lwg2701").First().Instrument.InstrumentId);
        Assert.Equal("SHFE.rb2701", index.Search("luowengang2701").First().Instrument.InstrumentId);
    }

    [Fact]
    public void ShortTypoFallsBackToBoundedEditDistance()
    {
        var results = Index.Search("rbb2701");
        Assert.NotEmpty(results);
        Assert.Equal("SHFE.rb2701", results[0].Instrument.InstrumentId);
        Assert.Contains("~", results[0].MatchedField);
    }

    [Fact]
    public void ExchangeAndClassFiltersAreApplied()
    {
        var dce = Index.Search("27", exchange: "DCE");
        Assert.All(dce, result => Assert.Equal("DCE", result.Instrument.ExchangeId));

        var options = Index.Search("rb", className: "OPTION");
        Assert.NotEmpty(options);
        Assert.All(options, result => Assert.Equal("OPTION", result.Instrument.ClassName));
        Assert.Contains(options, result => result.Instrument.InstrumentId == "SHFE.rb2701C3800");
    }

    [Fact]
    public void ExpiredInstrumentsAreExcludedByDefault()
    {
        Assert.DoesNotContain(Index.Search("rb2612"), result => result.Instrument.InstrumentId == "SHFE.rb2612");
        var all = InstrumentSearchIndex.Build(Instruments, includeExpired: true);
        Assert.Contains(all.Search("rb2612"), result => result.Instrument.InstrumentId == "SHFE.rb2612");
    }

    [Fact]
    public void IndexCanSearchThirtyThousandInstruments()
    {
        var many = Enumerable.Range(0, 30_000)
            .Select(index => Instrument(
                $"SHFE.rb{2_600 + index}",
                "SHFE",
                $"rb{2_600 + index}",
                $"螺纹钢{2_600 + index}",
                "rb",
                "螺纹钢",
                "FUTURE"))
            .ToArray();
        var index = InstrumentSearchIndex.Build(many);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var results = index.Search("lwg2701", 50);
        started.Stop();

        Assert.NotEmpty(results);
        Assert.True(started.ElapsedMilliseconds < 500, $"search took {started.ElapsedMilliseconds}ms");
    }

    private static InstrumentDto Instrument(
        string id,
        string exchange,
        string insId,
        string name,
        string productId,
        string productName,
        string className,
        bool expired = false) =>
        new()
        {
            InstrumentId = id,
            ExchangeId = exchange,
            InsId = insId,
            Name = name,
            ProductId = productId,
            ProductName = productName,
            Product = $"{exchange}.{productId}",
            ClassName = className,
            Expired = expired,
        };
}
