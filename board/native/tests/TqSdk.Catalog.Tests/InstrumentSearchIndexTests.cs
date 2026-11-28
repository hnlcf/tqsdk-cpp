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
    public void ProductCodePlusIndexAndContinuousTokensAreSearchable()
    {
        var index = InstrumentSearchIndex.Build(
        [
            Instrument("KQ.i@CZCE.MA", "KQ", "i@CZCE.MA", "甲醇指数", "MA", "甲醇", "FUTURE_INDEX"),
            Instrument("KQ.m@CZCE.MA", "KQ", "m@CZCE.MA", "甲醇主连", "MA", "甲醇", "FUTURE_CONT"),
            Instrument("CZCE.MA705", "CZCE", "MA705", "甲醇2705", "MA", "甲醇", "FUTURE"),
        ]);

        Assert.Equal("KQ.i@CZCE.MA", index.Search("mazs").First().Instrument.InstrumentId);
        Assert.Equal("KQ.m@CZCE.MA", index.Search("mazl").First().Instrument.InstrumentId);
        Assert.Equal("KQ.i@CZCE.MA", index.Search("jczs").First().Instrument.InstrumentId);
        Assert.Equal("KQ.m@CZCE.MA", index.Search("jczl").First().Instrument.InstrumentId);
        Assert.Equal("KQ.i@CZCE.MA", index.Search("jiachunzs").First().Instrument.InstrumentId);
        Assert.Equal("CZCE.MA705", index.Search("ma705").First().Instrument.InstrumentId);
        Assert.Equal("CZCE.MA705", index.Search("ma2705").First().Instrument.InstrumentId);
        Assert.Equal("CZCE.MA705", index.Search("jiachun705").First().Instrument.InstrumentId);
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

        // The first search pays JIT and lazy index construction, and a single
        // measurement on a shared CI runner picks up scheduler noise. Warm up
        // once, then guard on the best of five identical queries.
        var results = index.Search("lwg2701", 50);
        var best = long.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            results = index.Search("lwg2701", 50);
            started.Stop();
            best = Math.Min(best, started.ElapsedMilliseconds);
        }

        Assert.NotEmpty(results);
        Assert.True(best < 500, $"warm search took {best}ms");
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
