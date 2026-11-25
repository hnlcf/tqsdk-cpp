using TqSdk.Cache;
using TqSdk.Catalog;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.MarketData;

public sealed record CatalogRefreshResult(
    int InstrumentCount,
    bool FromApi,
    DateTimeOffset UpdatedAt);

public sealed class CatalogRepository
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(6);
    private const string UpdatedAtKey = "catalog_updated_at";

    private readonly IMarketDataApi _api;
    private readonly LocalMarketCache _cache;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private InstrumentSearchIndex? _index;
    private IReadOnlyList<InstrumentDto> _all = [];
    private Dictionary<string, InstrumentDto> _byId = new(StringComparer.Ordinal);

    public CatalogRepository(
        IMarketDataApi api,
        LocalMarketCache cache,
        TimeProvider? time = null)
    {
        _api = api;
        _cache = cache;
        _time = time ?? TimeProvider.System;
    }

    public int Count => _index?.Count ?? 0;
    public bool IsReady => Volatile.Read(ref _index) is not null;
    public DateTimeOffset? LastRefresh { get; private set; }

    public async Task<CatalogRefreshResult> InitializeAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cached = await _cache.LoadInstrumentsAsync(cancellationToken).ConfigureAwait(false);
            var updatedAt = await ReadUpdatedAtAsync(cancellationToken).ConfigureAwait(false);
            var stale = updatedAt is null || _time.GetUtcNow() - updatedAt > RefreshInterval;
            var fromApi = false;

            if (forceRefresh || cached.Count == 0 || stale)
            {
                try
                {
                    cached = await RefreshFromApiAsync(cancellationToken).ConfigureAwait(false);
                    fromApi = true;
                    updatedAt = _time.GetUtcNow();
                }
                catch when (cached.Count > 0)
                {
                    // Offline/stale cache is better than no catalog.
                }
            }

            BuildIndex(cached);
            LastRefresh = updatedAt;
            return new CatalogRefreshResult(cached.Count, fromApi, updatedAt ?? _time.GetUtcNow());
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task<CatalogRefreshResult> RefreshAsync(CancellationToken cancellationToken = default) =>
        await InitializeAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);

    public IReadOnlyList<InstrumentSearchResult> Search(
        string? query,
        int limit = 50,
        string? exchange = null,
        string? className = null)
    {
        var index = Volatile.Read(ref _index);
        return index is null ? [] : index.Search(query, limit, exchange, className);
    }

    public InstrumentDto? Find(string instrumentId)
    {
        return _byId.TryGetValue(instrumentId, out var instrument) ? instrument : null;
    }

    /// <summary>当前活动合约快照；用于合约列表页的首屏枚举。</summary>
    public IReadOnlyList<InstrumentDto> All => Volatile.Read(ref _all);

    private async Task<IReadOnlyList<InstrumentDto>> RefreshFromApiAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 20_000;
        var all = new List<InstrumentDto>(32_000);
        var offset = 0;
        while (true)
        {
            var page = await _api.GetInstrumentsAsync(
                limit: pageSize,
                offset: offset,
                includeExpired: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (page.Instruments.Count == 0) break;
            all.AddRange(page.Instruments);
            offset += page.Instruments.Count;
            var total = page.Catalog?.Total ?? 0;
            if (total > 0 && offset >= total) break;
            if (page.Instruments.Count < pageSize) break;
        }

        await _cache.ReplaceInstrumentsAsync(all, cancellationToken).ConfigureAwait(false);
        await _cache.SetMetaAsync(
            UpdatedAtKey,
            _time.GetUtcNow().ToUnixTimeSeconds().ToString(),
            cancellationToken).ConfigureAwait(false);
        return all;
    }

    private async Task<DateTimeOffset?> ReadUpdatedAtAsync(CancellationToken cancellationToken)
    {
        var raw = await _cache.GetMetaAsync(UpdatedAtKey, cancellationToken).ConfigureAwait(false);
        return long.TryParse(raw, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    private void BuildIndex(IReadOnlyList<InstrumentDto> instruments)
    {
        var index = InstrumentSearchIndex.Build(instruments);
        var byId = new Dictionary<string, InstrumentDto>(instruments.Count, StringComparer.Ordinal);
        foreach (var instrument in instruments)
        {
            byId[instrument.InstrumentId] = instrument;
        }
        _byId = byId;
        Volatile.Write(ref _all, instruments.ToArray());
        Volatile.Write(ref _index, index);
    }
}
