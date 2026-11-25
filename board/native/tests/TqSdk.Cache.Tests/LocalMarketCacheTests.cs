using TqSdk.Cache;
using TqSdk.Contracts;

namespace TqSdk.Cache.Tests;

public sealed class LocalMarketCacheTests
{
    [Fact]
    public async Task InstrumentCatalogRoundTrips()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        var instruments = new[]
        {
            Instrument("SHFE.rb2701", "SHFE", "rb2701", "螺纹钢2701", "rb", "螺纹钢"),
            Instrument("DCE.m2701", "DCE", "m2701", "豆粕2701", "m", "豆粕"),
        };

        await cache.ReplaceInstrumentsAsync(instruments);
        var loaded = await cache.LoadInstrumentsAsync();

        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, item => item.InstrumentId == "SHFE.rb2701");
        Assert.Contains(loaded, item => item.InstrumentId == "DCE.m2701");
        Assert.Equal("螺纹钢2701", loaded.Single(item => item.InstrumentId == "SHFE.rb2701").Name);
        Assert.All(loaded, item => Assert.Equal("FUTURE", item.ClassName));
        Assert.Equal(2, (await cache.GetStatsAsync()).Instruments);
    }

    [Fact]
    public async Task KlinesUpsertLoadAndPrune()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        const long duration = 60_000_000_000;
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var bars = Enumerable.Range(0, 5)
            .Select(index => new KlineBarDto
            {
                DateTime = TqTime.ToNanoseconds(start + index * 60_000),
                Open = 100 + index,
                High = 102 + index,
                Low = 99 + index,
                Close = 101 + index,
                Volume = 10 + index,
                OpenOi = 1_000 + index,
                CloseOi = 1_001 + index,
            })
            .ToArray();

        await cache.UpsertKlinesAsync("SHFE.rb2701", duration, bars);
        await cache.UpsertKlinesAsync("SHFE.rb2701", duration,
        [
            bars[^1] with { Close = 999, Volume = 999 },
        ]);

        var loaded = await cache.LoadKlinesAsync("SHFE.rb2701", duration, limit: 10);
        Assert.Equal(5, loaded.Count);
        Assert.Equal(999, loaded[^1].Close);
        Assert.Equal(999, loaded[^1].Volume);
        Assert.Equal(start, TqTime.ToMilliseconds(loaded[0].DateTime));

        var newerThan = TqTime.ToMilliseconds(bars[2].DateTime);
        var before = await cache.LoadKlinesAsync(
            "SHFE.rb2701",
            duration,
            limit: 10,
            before: TqTime.ToNanoseconds(newerThan));
        Assert.Equal(2, before.Count);

        await cache.PruneKlinesAsync(2);
        var pruned = await cache.LoadKlinesAsync("SHFE.rb2701", duration, limit: 10);
        Assert.Equal(2, pruned.Count);
        Assert.Equal(999, pruned[^1].Close);
    }

    [Fact]
    public async Task MetadataAndClearWork()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));

        await cache.SetMetaAsync("catalog_updated_at", "123");
        await cache.SetMetaAsync("catalog_updated_at", "456");
        Assert.Equal("456", await cache.GetMetaAsync("catalog_updated_at"));

        await cache.ClearAsync();
        Assert.Null(await cache.GetMetaAsync("catalog_updated_at"));
        Assert.Equal(0, (await cache.GetStatsAsync()).Instruments);
    }

    private static InstrumentDto Instrument(
        string id,
        string exchange,
        string insId,
        string name,
        string productId,
        string productName) =>
        new()
        {
            InstrumentId = id,
            ExchangeId = exchange,
            InsId = insId,
            Name = name,
            ProductId = productId,
            ProductName = productName,
            Product = $"{exchange}.{productId}",
            ClassName = "FUTURE",
        };

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "tqsdk-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch
            {
                // Temp cleanup is best effort.
            }
        }
    }
}
