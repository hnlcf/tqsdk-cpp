using TqSdk.Contracts;
using TqSdk.Strategy.Contracts;

namespace TqSdk.Desktop;

internal sealed record StrategyBacktestHistoryResult(
    IReadOnlyList<StrategyBar> Bars,
    bool HitLimit);

/// <summary>
/// 回测区间 K 线的分页回溯。节点历史页通常有服务端上限（常见 200 根），
/// 不能以“返回数小于请求数”判断结束；必须用每页最早一根继续向前翻页。
/// </summary>
internal static class StrategyBacktestHistory
{
    internal const int PageSize = 2_000;

    internal static async Task<StrategyBacktestHistoryResult> LoadWithResultAsync(
        string symbol,
        long durationNs,
        long? startMs,
        long? endMs,
        int maxBars,
        Func<string, long, int, long?, CancellationToken, Task<IReadOnlyList<KlineBarDto>>> fetchPage,
        CancellationToken cancellationToken)
    {
        var byTime = new Dictionary<long, StrategyBar>();
        // 节点 /kline 的 before 参数是纳秒；策略配置区间是毫秒，必须转换。
        long? beforeNs = endMs is > 0 ? TqTime.ToNanoseconds(endMs.Value + 1) : null;
        while (byTime.Count < maxBars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestLimit = Math.Clamp(maxBars - byTime.Count, 1, PageSize);
            var page = await fetchPage(
                    symbol,
                    durationNs,
                    requestLimit,
                    beforeNs,
                    cancellationToken)
                .ConfigureAwait(false);
            if (page.Count == 0) break;
            long earliest = long.MaxValue;
            foreach (var bar in page)
            {
                var timeMs = TqTime.ToMilliseconds(bar.DateTime);
                earliest = Math.Min(earliest, timeMs);
                if (startMs is > 0 && timeMs < startMs.Value) continue;
                if (endMs is > 0 && timeMs > endMs.Value) continue;
                byTime[timeMs] = new StrategyBar(
                    timeMs,
                    bar.Open,
                    bar.High,
                    bar.Low,
                    bar.Close,
                    bar.Volume);
            }
            if (startMs is > 0 && earliest <= startMs.Value) break;
            var nextBeforeNs = TqTime.ToNanoseconds(earliest);
            if (beforeNs is not null && nextBeforeNs >= beforeNs.Value) break;
            beforeNs = nextBeforeNs;
        }
        var values = byTime.Values.OrderBy(bar => bar.TimeMs).ToList();
        var hitLimit = byTime.Count >= maxBars;
        if (values.Count > maxBars)
        {
            AppLog.Info(
                "Strategy",
                $"backtest bars truncated to {maxBars} (requested {values.Count})");
            values = values.TakeLast(maxBars).ToList();
            hitLimit = true;
        }
        return new StrategyBacktestHistoryResult(values, hitLimit);
    }

    /// <summary>兼容只需要 K 线列表的调用；需要判断是否触顶时用 LoadWithResultAsync。</summary>
    internal static async Task<IReadOnlyList<StrategyBar>> LoadAsync(
        string symbol,
        long durationNs,
        long? startMs,
        long? endMs,
        int maxBars,
        Func<string, long, int, long?, CancellationToken, Task<IReadOnlyList<KlineBarDto>>> fetchPage,
        CancellationToken cancellationToken)
    {
        var result = await LoadWithResultAsync(
                symbol,
                durationNs,
                startMs,
                endMs,
                maxBars,
                fetchPage,
                cancellationToken)
            .ConfigureAwait(false);
        return result.Bars;
    }
}
