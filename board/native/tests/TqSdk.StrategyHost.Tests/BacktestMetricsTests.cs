using System.Globalization;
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

    [Fact]
    public void MetricsHaveStableNineteenRowGoldenOrderAndValues()
    {
        var summary = new BacktestSummary(
            StartTimeMs: 0,
            EndTimeMs: 86_400_000,
            Bars: 42,
            InitialEquity: 100_000,
            FinalEquity: 101_000,
            TotalReturn: 0.01,
            AnnualizedReturn: 0.02,
            MaxDrawdown: 0.03,
            Sharpe: 1.23,
            ClosedTrades: 4,
            WinningTrades: 3,
            LosingTrades: 1,
            WinRate: 0.75,
            GrossProfit: 300,
            GrossLoss: -100,
            ProfitFactor: 3,
            AverageTrade: 50,
            RealizedPnl: 200,
            Commission: 4,
            TotalFills: 7);
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-CN");
            var metrics = summary.Metrics();
            Assert.Equal(
                [
                    "区间", "K 线数量", "初始权益", "期末权益", "净盈亏", "总收益率",
                    "年化收益率", "最大回撤", "夏普比率", "平仓次数", "盈利 / 亏损",
                    "胜率", "盈利总额", "亏损总额", "盈亏比", "平均每笔",
                    "已实现盈亏", "手续费", "成交笔数",
                ],
                metrics.Select(item => item.Label));
            Assert.Equal(
                [
                    "1970-01-01 08:00 → 1970-01-02 08:00", "42", "100,000.00",
                    "101,000.00", "1,000.00", "1.00%", "2.00%", "3.00%", "1.23",
                    "4", "3 / 1", "75.00%", "300.00", "-100.00", "3.00", "50.00",
                    "200.00", "4.00", "7",
                ],
                metrics.Select(item => item.Value));
            Assert.Equal(19, metrics.Select(item => item.Label).Distinct().Count());
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ThousandFillsRemainConsistentAndSummarized()
    {
        const string symbol = "SHFE.rb2701";
        var account = new ShadowStrategyAccount(
            initialEquity: 1_000_000,
            commissionPerLot: 1,
            multiplier: _ => 10);
        long time = 0;
        for (var index = 0; index < 600; index++)
        {
            var entry = 3_000 + index % 5;
            var exit = entry + (index % 2 == 0 ? 2 : -1);
            account.Mark(symbol, entry, time++);
            account.Apply(new StrategyIntent(StrategyIntentKind.Open, symbol, 1), time++, out _);
            account.Mark(symbol, exit, time++);
            account.Apply(
                new StrategyIntent(StrategyIntentKind.TargetPosition, symbol, 0),
                time++,
                out _);
        }

        Assert.Equal(1_200, account.Fills.Count);
        var summary = BacktestMetrics.Compute(account, 2_400, 0, time, 60_000_000_000);
        Assert.Equal(1_200, summary.TotalFills);
        Assert.Equal(600, summary.ClosedTrades);
        Assert.Equal(300, summary.WinningTrades);
        Assert.Equal(300, summary.LosingTrades);
        Assert.Equal(0.5, summary.WinRate, 12);
        Assert.Equal(6_000, summary.GrossProfit, 6);
        Assert.Equal(-3_000, summary.GrossLoss, 6);
        Assert.Equal(2, summary.ProfitFactor, 6);
        Assert.Equal(1_200, summary.Commission, 6);
        Assert.Equal(1_001_800, summary.FinalEquity, 6);
        Assert.Equal(account.Equity, summary.FinalEquity, 6);
        Assert.Equal(19, summary.Metrics().Count);
    }
}
