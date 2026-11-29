using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.StrategyHost.Tests;

public sealed class BacktestMetricsTests
{
    [Fact]
    public void WinningCloseComputesSummaryAndMarksCloseFills()
    {
        var account = new ShadowStrategyAccount(
            initialEquity: 100_000,
            commissionPerLot: 2,
            multiplier: _ => 10);
        account.Mark("SHFE.rb2701", 100, 1);
        account.Apply(
            new StrategyIntent(StrategyIntentKind.Open, "SHFE.rb2701", 1),
            2,
            out _);
        account.Mark("SHFE.rb2701", 110, 3);
        account.Apply(
            new StrategyIntent(StrategyIntentKind.TargetPosition, "SHFE.rb2701", 0),
            4,
            out _);

        var summary = BacktestMetrics.Compute(account, 4, 1, 4, 60_000_000_000);

        Assert.False(account.Fills[0].IsClose);
        Assert.True(account.Fills[1].IsClose);
        Assert.Equal(2, summary.TotalFills);
        Assert.Equal(1, summary.ClosedTrades);
        Assert.Equal(1, summary.WinningTrades);
        Assert.Equal(0, summary.LosingTrades);
        Assert.Equal(1, summary.WinRate);
        Assert.Equal(100, summary.GrossProfit, 6);
        Assert.Equal(4, summary.Commission, 6);
        Assert.Equal(100_096, summary.FinalEquity, 6);
        Assert.True(summary.TotalReturn > 0);
        Assert.True(double.IsPositiveInfinity(summary.ProfitFactor));
        Assert.Equal(19, summary.Metrics().Count);
        Assert.Contains(summary.Metrics(), item => item.Label == "夏普比率");
        Assert.Contains(summary.Metrics(), item => item.Label == "最大回撤");
        Assert.Equal("∞", summary.Metrics().Single(item => item.Label == "盈亏比").Value);
    }

    [Fact]
    public void LosingCloseComputesProfitFactorAndAverageTrade()
    {
        var account = new ShadowStrategyAccount(
            initialEquity: 50_000,
            commissionPerLot: 1,
            multiplier: _ => 10);
        account.Mark("DCE.m2701", 3_000, 10);
        account.Apply(
            new StrategyIntent(StrategyIntentKind.Open, "DCE.m2701", 3),
            11,
            out _);
        account.Mark("DCE.m2701", 2_990, 12);
        account.Apply(
            new StrategyIntent(StrategyIntentKind.TargetPosition, "DCE.m2701", 0),
            13,
            out _);

        var summary = BacktestMetrics.Compute(account, 3, 10, 13, 300_000_000_000);

        Assert.Equal(1, summary.LosingTrades);
        Assert.Equal(0, summary.WinningTrades);
        Assert.Equal(0, summary.WinRate);
        Assert.Equal(-300, summary.GrossLoss, 6);
        Assert.Equal(0, summary.ProfitFactor, 6);
        Assert.Equal(-300, summary.AverageTrade, 6);
        Assert.Equal(-306, summary.NetPnl, 6);
        Assert.True(summary.MaxDrawdown > 0);
    }

    [Fact]
    public void EmptyBacktestProducesFiniteZeroMetrics()
    {
        var account = new ShadowStrategyAccount(initialEquity: 100_000);
        account.Mark("SHFE.rb2701", 3_800, 1);

        var summary = BacktestMetrics.Compute(account, 1, 1, 1, 60_000_000_000);

        Assert.Equal(0, summary.ClosedTrades);
        Assert.Equal(0, summary.WinRate);
        Assert.Equal(0, summary.Sharpe);
        Assert.Equal(0, summary.ProfitFactor);
        Assert.Equal(0, summary.TotalFills);
        Assert.Equal(100_000, summary.FinalEquity);
        Assert.False(double.IsNaN(summary.AnnualizedReturn));
    }
}
