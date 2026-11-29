using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.StrategyHost.Tests;

public sealed class ShadowAccountTests
{
    private static StrategyDescriptor Descriptor() => new(
        "user.shadow-test",
        "影子测试",
        "1.0.0",
        StrategyApi.Version,
        [new StrategyParameterDescriptor("fast", "快线", 5, 2, 20, 1)],
        ["SHFE.rb2701"]);

    [Fact]
    public void TargetPositionMarksToMarketAndClosesWithRealizedPnl()
    {
        var account = new ShadowStrategyAccount(
            initialEquity: 100_000,
            multiplier: _ => 10);
        account.Mark("SHFE.rb2701", 100, 1);
        var open = account.Apply(
            new StrategyIntent(StrategyIntentKind.TargetPosition, "SHFE.rb2701", 1),
            2,
            out var note);
        Assert.Null(note);
        Assert.NotNull(open);
        Assert.True(open!.IsBuy);
        Assert.Equal(1, account.Position("SHFE.rb2701"));
        Assert.Equal(0, account.RealizedPnl);
        Assert.Equal(100_000, account.Equity);

        account.Mark("SHFE.rb2701", 110, 3);
        Assert.Equal(100, account.UnrealizedPnl);
        Assert.Equal(100_100, account.Equity);

        var close = account.Apply(
            new StrategyIntent(StrategyIntentKind.TargetPosition, "SHFE.rb2701", 0),
            4,
            out note);
        Assert.Null(note);
        Assert.False(close!.IsBuy);
        Assert.Equal(0, account.Position("SHFE.rb2701"));
        Assert.Equal(100, account.RealizedPnl);
        Assert.Equal(100_100, account.Cash);
        Assert.Equal(100_100, account.Equity);
        Assert.True(account.EquityCurve.Count >= 4);
    }

    [Fact]
    public void FlipPositionRealizesOldLegAndOpensNewAverage()
    {
        var account = new ShadowStrategyAccount(
            initialEquity: 100_000,
            multiplier: _ => 10);
        account.Mark("SHFE.rb2701", 100, 1);
        account.Apply(new StrategyIntent(StrategyIntentKind.Open, "SHFE.rb2701", 1), 2, out _);
        account.Mark("SHFE.rb2701", 90, 3);
        account.Apply(
            new StrategyIntent(StrategyIntentKind.TargetPosition, "SHFE.rb2701", -1),
            4,
            out var note);
        Assert.Null(note);
        Assert.Equal(-1, account.Position("SHFE.rb2701"));
        Assert.Equal(-100, account.RealizedPnl);
        Assert.Equal(99_900, account.Cash);
        account.Mark("SHFE.rb2701", 80, 5);
        Assert.Equal(100, account.UnrealizedPnl);
        Assert.Equal(100_000, account.Equity);
    }

    [Fact]
    public void CommissionIsChargedPerLotAndRejectsMissingPrice()
    {
        var account = new ShadowStrategyAccount(
            initialEquity: 10_000,
            commissionPerLot: 2);
        var rejected = account.Apply(
            new StrategyIntent(StrategyIntentKind.Open, "SHFE.rb2701", 1),
            1,
            out var note);
        Assert.Null(rejected);
        Assert.Equal("no market price", note);

        account.Mark("SHFE.rb2701", 100, 2);
        account.Apply(new StrategyIntent(StrategyIntentKind.Open, "SHFE.rb2701", 2), 3, out _);
        account.Apply(new StrategyIntent(StrategyIntentKind.Close, "SHFE.rb2701", 2), 4, out _);
        Assert.Equal(0, account.Position("SHFE.rb2701"));
        Assert.Equal(8, account.Commission);
        Assert.Equal(10_000 - 8, account.Equity);
    }

    [Fact]
    public void SessionRecordsLogsAndDeduplicatesBars()
    {
        var session = new StrategySession(
            Descriptor(),
            new Dictionary<string, double>(),
            60_000_000_000);
        Assert.True(session.ShouldAcceptBar("SHFE.rb2701", 100));
        Assert.False(session.ShouldAcceptBar("SHFE.rb2701", 100));
        Assert.True(session.ShouldAcceptBar("SHFE.rb2701", 101));
        session.MarkPrice("SHFE.rb2701", 100, 100);
        session.Apply(
            new StrategyDecision(
                [new StrategyIntent(
                    StrategyIntentKind.TargetPosition,
                    "SHFE.rb2701",
                    1,
                    "test")],
                "买入")
            {
                Plots = [new StrategyPlotSample("fast", 101.5)],
            },
            100,
            "SHFE.rb2701");
        session.Apply(new StrategyDecision([])
        {
            Plots = [new StrategyPlotSample("fast", 102.5)],
        }, 101, "SHFE.rb2701");
        Assert.Single(session.Intents);
        Assert.Equal(2, session.PlotSeries("fast").Count);
        Assert.Equal(102.5, session.PlotSeries("fast")[^1].Value);
        Assert.Contains(session.Logs, line => line.Contains("买入", StringComparison.Ordinal));
        Assert.Contains(session.Logs, line => line.Contains("TargetPosition", StringComparison.Ordinal));
        Assert.Equal(1, session.Account.Position("SHFE.rb2701"));
    }

    [Fact]
    public void SessionCanOverrideBacktestSymbolWithContinuousOrIndex()
    {
        var session = new StrategySession(
            Descriptor(),
            new Dictionary<string, double>(),
            60_000_000_000,
            symbols: ["KQ.i@SHFE.rb"]);
        Assert.Single(session.Symbols);
        Assert.Equal("KQ.i@SHFE.rb", session.Symbols[0]);
    }
}
