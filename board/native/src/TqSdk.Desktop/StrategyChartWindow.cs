using TqSdk.Strategy.Contracts;

namespace TqSdk.Desktop;

/// <summary>
/// 策略图表的可见 K 线窗口。回测运行中只喂最近一段以控制逐根刷新开销；
/// 回测结束后切回完整区间，用户才能向前拖动查看 2019 等更早的 K 线。
/// </summary>
internal static class StrategyChartWindow
{
    internal const int RunningWindowBars = 600;

    internal static IReadOnlyList<StrategyBar> Select(
        IReadOnlyList<StrategyBar> source,
        bool showFullHistory)
    {
        if (showFullHistory || source.Count <= RunningWindowBars) return source;
        return source.Skip(source.Count - RunningWindowBars).ToArray();
    }

    /// <summary>返回第一根时间不小于 timeMs 的 bar；全部更早时返回末根。</summary>
    internal static int NearestIndex(IReadOnlyList<StrategyBar> bars, long timeMs)
    {
        if (bars.Count == 0) return -1;
        var low = 0;
        var high = bars.Count - 1;
        var result = bars.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (bars[middle].TimeMs >= timeMs)
            {
                result = middle;
                high = middle - 1;
            }
            else
            {
                low = middle + 1;
            }
        }
        return result;
    }
}
