using TqSdk.Contracts;

namespace TqSdk.Desktop;

/// <summary>多账户汇总的纯计算逻辑，便于独立验证净敞口不会改变账户明细。</summary>
internal static class AccountSummaryMath
{
    public static List<SummaryPositionRow> BuildNetPositions(PortfolioResponseDto portfolio) =>
        BuildNetPositions(portfolio, null, "全部账户 · 净敞口");

    public static List<SummaryPositionRow> BuildNetPositions(
        PortfolioResponseDto portfolio,
        IReadOnlySet<string>? accountIds,
        string label = "全部账户 · 净敞口")
    {
        return portfolio.Accounts
            .Where(pair => accountIds is null || accountIds.Contains(pair.Key))
            .SelectMany(pair => pair.Value.Positions.Select(position => (pair.Key, Position: position)))
            .GroupBy(item => item.Position.InstrumentId, StringComparer.Ordinal)
            .Select(group =>
            {
                var longVolume = group.Sum(item => item.Position.VolumeLong ?? 0);
                var shortVolume = group.Sum(item => item.Position.VolumeShort ?? 0);
                return new SummaryPositionRow(
                    "*",
                    label,
                    group.Key,
                    longVolume,
                    shortVolume,
                    longVolume - shortVolume,
                    group.Select(item => item.Position.LastPrice).FirstOrDefault(value => value is > 0),
                    Sum(group.Select(item => item.Position.FloatProfit)),
                    Sum(group.Select(item => item.Position.Margin)));
            })
            .OrderBy(row => row.InstrumentId, StringComparer.Ordinal)
            .ToList();
    }

    private static double? Sum(IEnumerable<double?> values)
    {
        var seen = false;
        var total = 0.0;
        foreach (var value in values)
        {
            if (value is null || !double.IsFinite(value.Value)) continue;
            total += value.Value;
            seen = true;
        }
        return seen ? total : null;
    }
}
