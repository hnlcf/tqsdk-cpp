using TqSdk.Cache;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;
using Xunit.Abstractions;

namespace TqSdk.MarketData.Tests;

public sealed class MarketDataRepositoryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task KlineUsesCacheWhenFreshAndRefreshesWhenStale()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        var now = new DateTimeOffset(2026, 1, 5, 1, 30, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(now);
        var bars = Enumerable.Range(0, 3)
            .Select(index => Bar(now.AddMinutes(index - 2), 100 + index))
            .ToArray();
        var api = new FakeMarketDataApi
        {
            KlineResponse = new KlineResponseDto
            {
                Symbol = "SHFE.rb2701",
                DurationNs = 60_000_000_000,
                Bars = bars,
            },
        };
        var repository = new MarketDataRepository(api, cache, time);

        var first = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 3);
        Assert.False(first.FromCache);
        Assert.Equal(3, first.Bars.Count);
        Assert.Equal(1, api.KlineCalls);

        var second = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 3);
        Assert.True(second.FromCache);
        Assert.False(second.IsStale);
        Assert.Equal(1, api.KlineCalls);

        time.Advance(TimeSpan.FromMinutes(10));
        var third = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 3);
        Assert.False(third.FromCache);
        Assert.Equal(2, api.KlineCalls);
    }

    [Fact]
    public async Task HistoricalKlineForwardsBeforeCursor()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        var now = new DateTimeOffset(2026, 1, 5, 1, 30, 0, TimeSpan.Zero);
        var api = new FakeMarketDataApi
        {
            KlineResponse = new KlineResponseDto { Bars = [Bar(now, 100)] },
        };
        var repository = new MarketDataRepository(api, cache, new ManualTimeProvider(now));

        var before = TqTime.ToNanoseconds(now.AddMinutes(1).ToUnixTimeMilliseconds());
        var result = await repository.GetKlineAsync(
            "SHFE.rb2701",
            60_000_000_000,
            10,
            before: before);

        Assert.Single(result.Bars);
        Assert.Equal(before, api.LastBefore);
        Assert.Equal(1, api.KlineCalls);
    }

    [Fact]
    public async Task KlineFallsBackToStaleCacheWhenNodeFails()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        var now = new DateTimeOffset(2026, 1, 5, 1, 30, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(now);
        var api = new FakeMarketDataApi
        {
            KlineResponse = new KlineResponseDto
            {
                Bars = [Bar(now, 100)],
            },
        };
        var repository = new MarketDataRepository(api, cache, time);
        await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 1);

        time.Advance(TimeSpan.FromHours(2));
        api.Fail = true;
        var result = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 1);

        Assert.True(result.FromCache);
        Assert.True(result.IsStale);
        Assert.Single(result.Bars);
    }

    [Fact]
    public async Task LiveNodeCatalogRefreshAndPinyinSearch()
    {
        var url = Environment.GetEnvironmentVariable("TQSDK_LIVE_NODE_URL");
        if (string.IsNullOrWhiteSpace(url)) return;
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        using var api = new TqSdkRestClient(new TqSdkConnectionOptions { BaseUri = new Uri(url) });
        var repository = new CatalogRepository(api, cache);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await repository.InitializeAsync(forceRefresh: true);
        stopwatch.Stop();

        output.WriteLine(
            $"catalog live: {result.InstrumentCount:N0} instruments in {stopwatch.Elapsed.TotalMilliseconds:F0}ms");
        Assert.True(result.InstrumentCount > 1_000);
        var searchWatch = System.Diagnostics.Stopwatch.StartNew();
        var matches = repository.Search("lwg2701", 5);
        searchWatch.Stop();
        Assert.NotEmpty(matches);
        output.WriteLine($"search lwg2701: {searchWatch.Elapsed.TotalMilliseconds:F1}ms · " + string.Join(", ", matches.Select(item => $"{item.Instrument.InstrumentId}:{item.Score}:{item.MatchedField}")));
        Assert.Contains(matches, item => item.Instrument.InstrumentId == "SHFE.rb2701");
    }

    [Fact]
    public async Task LiveNodeKlineReadThroughAndCache()
    {
        var url = Environment.GetEnvironmentVariable("TQSDK_LIVE_NODE_URL");
        if (string.IsNullOrWhiteSpace(url)) return;
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        using var api = new TqSdkRestClient(new TqSdkConnectionOptions { BaseUri = new Uri(url) });
        var repository = new MarketDataRepository(api, cache);

        var first = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 20);
        Assert.NotEmpty(first.Bars);
        var stats = await cache.GetStatsAsync();
        output.WriteLine(
            $"live kline: {first.Bars.Count} bars, from_cache={first.FromCache}, "
            + $"cache_klines={stats.Klines}, cache_series={stats.KlineSeries}");

        var second = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 20);
        Assert.NotEmpty(second.Bars);
        Assert.True((await cache.GetStatsAsync()).Klines >= 20);
    }

    [Fact]
    public async Task OutsideTradingSessionOldCacheIsAccepted()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        var chinaClose = new DateTimeOffset(2026, 1, 1, 7, 0, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero));
        var bars = Enumerable.Range(0, 3)
            .Select(index => Bar(chinaClose.AddMinutes(index - 2), 100 + index))
            .ToArray();
        await cache.UpsertKlinesAsync("SHFE.rb2701", 60_000_000_000, bars);
        var api = new FakeMarketDataApi();
        var repository = new MarketDataRepository(api, cache, time);

        var result = await repository.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 3);

        Assert.True(result.FromCache);
        Assert.False(result.IsStale);
        Assert.Equal(0, api.KlineCalls);
    }

    [Fact]
    public void TradingSessionWindowsAreAsiaShanghai()
    {
        Assert.True(TradingSession.IsOpen(new DateTimeOffset(2026, 1, 5, 1, 0, 0, TimeSpan.Zero)));
        Assert.True(TradingSession.IsOpen(new DateTimeOffset(2026, 1, 5, 6, 0, 0, TimeSpan.Zero)));
        Assert.False(TradingSession.IsOpen(new DateTimeOffset(2026, 1, 5, 4, 30, 0, TimeSpan.Zero)));
        Assert.False(TradingSession.IsOpen(new DateTimeOffset(2026, 1, 3, 1, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task CatalogRefreshesApiThenUsesCacheUntilStale()
    {
        using var temp = new TempDirectory();
        using var cache = new LocalMarketCache(Path.Combine(temp.Path, "cache.sqlite3"));
        var now = new DateTimeOffset(2026, 1, 5, 1, 30, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(now);
        var api = new FakeMarketDataApi
        {
            Instruments =
            [
                Instrument("SHFE.rb2701", "SHFE", "rb2701", "螺纹钢2701", "rb", "螺纹钢"),
                Instrument("DCE.m2701", "DCE", "m2701", "豆粕2701", "m", "豆粕"),
            ],
        };
        var repository = new CatalogRepository(api, cache, time);

        var first = await repository.InitializeAsync();
        Assert.True(first.FromApi);
        Assert.Equal(2, repository.Count);
        Assert.Equal("SHFE.rb2701", repository.Search("lwg2701").First().Instrument.InstrumentId);
        Assert.Equal(1, api.CatalogCalls);

        var second = await repository.InitializeAsync();
        Assert.False(second.FromApi);
        Assert.Equal(1, api.CatalogCalls);

        time.Advance(TimeSpan.FromHours(7));
        var third = await repository.InitializeAsync();
        Assert.True(third.FromApi);
        Assert.Equal(2, api.CatalogCalls);
    }

    private static KlineBarDto Bar(DateTimeOffset time, double close) =>
        new()
        {
            DateTime = time.ToUnixTimeMilliseconds() * 1_000_000,
            Open = close,
            High = close + 1,
            Low = close - 1,
            Close = close,
            Volume = 1,
        };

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

    private sealed class FakeMarketDataApi : IMarketDataApi
    {
        public int KlineCalls { get; private set; }
        public long? LastBefore { get; private set; }
        public int CatalogCalls { get; private set; }
        public bool Fail { get; set; }
        public KlineResponseDto KlineResponse { get; set; } = new();
        public IReadOnlyList<InstrumentDto> Instruments { get; set; } = [];

        public Task<KlineResponseDto> GetKlineAsync(
            string symbol,
            long durationNs,
            int limit = 500,
            long? before = null,
            int? width = null,
            CancellationToken cancellationToken = default)
        {
            KlineCalls++;
            LastBefore = before;
            if (Fail) throw new InvalidOperationException("node offline");
            return Task.FromResult(KlineResponse);
        }

        public Task<CatalogResponseDto> GetInstrumentsAsync(
            int limit = 20_000,
            int offset = 0,
            string? query = null,
            string? exchange = null,
            string? classes = null,
            bool includeExpired = false,
            CancellationToken cancellationToken = default)
        {
            CatalogCalls++;
            if (Fail) throw new InvalidOperationException("node offline");
            var page = Instruments.Skip(offset).Take(limit).ToArray();
            return Task.FromResult(new CatalogResponseDto
            {
                Instruments = page,
                Count = page.Length,
                Catalog = new CatalogStatusDto { Total = Instruments.Count },
            });
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "tqsdk-market-" + Guid.NewGuid().ToString("N"));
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
                // Best effort temp cleanup.
            }
        }
    }
}
