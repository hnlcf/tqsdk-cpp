using TqSdk.Cache;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.MarketData;

public sealed record KlineLoadResult(
    IReadOnlyList<KlineBarDto> Bars,
    bool FromCache,
    bool IsStale);

public sealed class MarketDataRepository
{
    private readonly IMarketDataApi _api;
    private readonly LocalMarketCache _cache;
    private readonly TimeProvider _time;

    public MarketDataRepository(
        IMarketDataApi api,
        LocalMarketCache cache,
        TimeProvider? time = null)
    {
        _api = api;
        _cache = cache;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Read-through K-line load. Cache is returned only when it is complete
    /// enough and the newest bar is not older than two durations; otherwise
    /// node is queried and the cache is updated.
    /// </summary>
    public async Task<KlineLoadResult> GetKlineAsync(
        string symbol,
        long durationNs,
        int limit = 500,
        int? width = null,
        long? before = null,
        CancellationToken cancellationToken = default)
    {
        var cached = await _cache.LoadKlinesAsync(
            symbol,
            durationNs,
            limit,
            before,
            cancellationToken).ConfigureAwait(false);
        if (before is null && IsFresh(cached, durationNs, limit))
        {
            return new KlineLoadResult(cached, FromCache: true, IsStale: false);
        }

        try
        {
            var response = await _api.GetKlineAsync(
                symbol,
                durationNs,
                limit,
                before: before,
                width: width,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await _cache.UpsertKlinesAsync(
                symbol,
                durationNs,
                response.Bars,
                cancellationToken).ConfigureAwait(false);
            var merged = await _cache.LoadKlinesAsync(
                symbol,
                durationNs,
                limit,
                before,
                cancellationToken).ConfigureAwait(false);
            return new KlineLoadResult(merged, FromCache: false, IsStale: false);
        }
        catch when (cached.Count > 0)
        {
            return new KlineLoadResult(cached, FromCache: true, IsStale: true);
        }
    }

    private bool IsFresh(IReadOnlyList<KlineBarDto> bars, long durationNs, int limit)
    {
        if (bars.Count < limit || bars.Count == 0) return false;
        var now = _time.GetUtcNow();
        if (!TradingSession.IsOpen(now)) return true;
        var latestMs = TqTime.ToMilliseconds(bars[^1].DateTime);
        var toleranceMs = Math.Max(1_000, durationNs / 1_000_000 * 2);
        return latestMs >= now.ToUnixTimeMilliseconds() - toleranceMs;
    }
}
