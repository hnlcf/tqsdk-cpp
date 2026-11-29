namespace TqSdk.Strategy.Trading;

/// <summary>一次回测结束后的汇总指标；按权益曲线与平仓成交计算。</summary>
public sealed record BacktestSummary(
    long StartTimeMs,
    long EndTimeMs,
    int Bars,
    double InitialEquity,
    double FinalEquity,
    double TotalReturn,
    double AnnualizedReturn,
    double MaxDrawdown,
    double Sharpe,
    int ClosedTrades,
    int WinningTrades,
    int LosingTrades,
    double WinRate,
    double GrossProfit,
    double GrossLoss,
    double ProfitFactor,
    double AverageTrade,
    double RealizedPnl,
    double Commission,
    double TotalFills)
{
    public double NetPnl => FinalEquity - InitialEquity;

    public IReadOnlyList<(string Label, string Value)> Metrics() =>
    [
        ("区间", $"{TimeText(StartTimeMs)} → {TimeText(EndTimeMs)}"),
        ("K 线数量", Bars.ToString("N0")),
        ("初始权益", InitialEquity.ToString("N2")),
        ("期末权益", FinalEquity.ToString("N2")),
        ("净盈亏", NetPnl.ToString("N2")),
        ("总收益率", TotalReturn.ToString("P2")),
        ("年化收益率", AnnualizedReturn.ToString("P2")),
        ("最大回撤", MaxDrawdown.ToString("P2")),
        ("夏普比率", Sharpe.ToString("F2")),
        ("平仓次数", ClosedTrades.ToString("N0")),
        ("盈利 / 亏损", $"{WinningTrades:N0} / {LosingTrades:N0}"),
        ("胜率", WinRate.ToString("P2")),
        ("盈利总额", GrossProfit.ToString("N2")),
        ("亏损总额", GrossLoss.ToString("N2")),
        ("盈亏比", double.IsPositiveInfinity(ProfitFactor) ? "∞" : ProfitFactor.ToString("F2")),
        ("平均每笔", AverageTrade.ToString("N2")),
        ("已实现盈亏", RealizedPnl.ToString("N2")),
        ("手续费", Commission.ToString("N2")),
        ("成交笔数", TotalFills.ToString("N0")),
    ];

    private static string TimeText(long timeMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("yyyy-MM-dd HH:mm");
}

public static class BacktestMetrics
{
    /// <summary>
    /// 按 bar 级权益曲线计算收益/波动指标。夏普使用周期收益均值/标准差，
    /// 年化因子按 252 个交易日、每日 8 小时折算；日线以上使用 252。
    /// </summary>
    public static BacktestSummary Compute(
        ShadowStrategyAccount account,
        int bars,
        long startTimeMs,
        long endTimeMs,
        long periodNs)
    {
        var initial = Math.Max(1e-9, account.InitialEquity);
        var final = account.Equity;
        var totalReturn = final / initial - 1.0;
        var seconds = Math.Max(1.0, (endTimeMs - startTimeMs) / 1000.0);
        var years = Math.Max(1.0 / 365.0, seconds / (365.0 * 24 * 3600));
        var annualized = final <= 0
            ? -1.0
            : Math.Pow(final / initial, 1.0 / years) - 1.0;

        var sharpe = Sharpe(account.EquityCurve, periodNs);
        var closed = account.Fills
            .Where(fill => fill.IsClose && Math.Abs(fill.RealizedPnl) > 1e-9)
            .ToArray();
        var wins = closed.Count(fill => fill.RealizedPnl > 0);
        var losses = closed.Count(fill => fill.RealizedPnl < 0);
        var grossProfit = closed.Where(fill => fill.RealizedPnl > 0).Sum(fill => fill.RealizedPnl);
        var grossLoss = closed.Where(fill => fill.RealizedPnl < 0).Sum(fill => fill.RealizedPnl);
        var profitFactor = grossLoss < 0
            ? grossProfit / Math.Abs(grossLoss)
            : grossProfit > 0 ? double.PositiveInfinity : 0;
        return new BacktestSummary(
            startTimeMs,
            endTimeMs,
            bars,
            account.InitialEquity,
            final,
            totalReturn,
            annualized,
            account.MaxDrawdown,
            sharpe,
            closed.Length,
            wins,
            losses,
            closed.Length == 0 ? 0 : (double)wins / closed.Length,
            grossProfit,
            grossLoss,
            profitFactor,
            closed.Length == 0 ? 0 : closed.Average(fill => fill.RealizedPnl),
            account.RealizedPnl,
            account.Commission,
            account.Fills.Count);
    }

    private static double Sharpe(IReadOnlyList<EquityPoint> curve, long periodNs)
    {
        if (curve.Count < 3) return 0;
        // 先按交易日取收盘权益，再做日收益年化；分钟级收益直接年化会被
        // 交易频率放大到不具可比性的数值。
        var daily = curve
            .GroupBy(point => DateTimeOffset.FromUnixTimeMilliseconds(point.TimeMs)
                .ToOffset(TimeSpan.FromHours(8)).Date)
            .Select(group => group.Last().Equity)
            .ToArray();
        var returns = new List<double>();
        if (daily.Length >= 3)
        {
            for (var index = 1; index < daily.Length; index++)
            {
                if (daily[index - 1] <= 0) continue;
                returns.Add(daily[index] / daily[index - 1] - 1.0);
            }
        }
        else
        {
            for (var index = 1; index < curve.Count; index++)
            {
                if (curve[index - 1].Equity <= 0) continue;
                returns.Add(curve[index].Equity / curve[index - 1].Equity - 1.0);
            }
        }
        if (returns.Count < 3) return 0;
        var mean = returns.Average();
        var variance = returns.Sum(value => (value - mean) * (value - mean))
                       / Math.Max(1, returns.Count - 1);
        var standardDeviation = Math.Sqrt(variance);
        if (standardDeviation <= 1e-12) return 0;
        var periodsPerYear = daily.Length >= 3
            ? 252.0
            : 252.0 * 8 * 60 / Math.Max(1.0, periodNs / 60_000_000_000.0);
        return mean / standardDeviation * Math.Sqrt(periodsPerYear);
    }
}
