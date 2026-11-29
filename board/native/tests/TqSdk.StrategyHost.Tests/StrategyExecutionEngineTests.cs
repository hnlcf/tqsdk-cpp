using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.StrategyHost.Tests;

public sealed class StrategyExecutionEngineTests
{
    [Fact]
    public async Task ExecutesTargetAndDeduplicatesAcrossRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-strategy-exec-{Guid.NewGuid():N}.json");
        try
        {
            var sink = new FakeSink();
            var journal = new StrategyExecutionJournal(path);
            var engine = new StrategyExecutionEngine(journal);
            var intents = new[] { Target("SHFE.rb2701", 1) };
            var first = await engine.ExecuteAsync(
                "builtin.sma-cross", Settings(), "A", intents, "SHFE.rb2701",
                1_000, 3_800, 1, 1, sink);
            Assert.Single(first);
            Assert.Equal("Submitted", first[0].Status);
            Assert.Single(sink.Orders);
            Assert.Equal("BUY", sink.Orders[0].Direction);
            Assert.Equal("OPEN", sink.Orders[0].Offset);
            Assert.Equal(1, sink.Orders[0].Volume);
            Assert.Equal(1, sink.Position("SHFE.rb2701"));
            // 模拟“委托已提交但银行/柜台回报尚未到”，持仓仍是 0；
            // 幂等日志必须阻止同一 bar 再次报单。
            sink.SetPosition("SHFE.rb2701", 0);

            var duplicate = await engine.ExecuteAsync(
                "builtin.sma-cross", Settings(), "A", intents, "SHFE.rb2701",
                1_000, 3_800, 1, 1, sink);
            Assert.Equal("Duplicate", duplicate[0].Status);
            Assert.Single(sink.Orders);

            sink.SetPosition("SHFE.rb2701", 0);
            var restarted = new StrategyExecutionEngine(new StrategyExecutionJournal(path));
            var afterRestart = await restarted.ExecuteAsync(
                "builtin.sma-cross", Settings(), "A", intents, "SHFE.rb2701",
                1_000, 3_800, 1, 1, sink);
            Assert.Equal("Duplicate", afterRestart[0].Status);
            Assert.Single(sink.Orders);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SplitsCloseAndOpenWhenTargetCrossesZero()
    {
        var sink = new FakeSink();
        sink.SetPosition("SHFE.rb2701", 2);
        var engine = new StrategyExecutionEngine(new StrategyExecutionJournal());
        var records = await engine.ExecuteAsync(
            "s", Settings(), "A", [Target("SHFE.rb2701", -1)], "SHFE.rb2701",
            1_000, 3_800, 1, 1, sink);

        Assert.Equal(2, records.Count);
        Assert.Equal(("SELL", "CLOSE", 2L), (sink.Orders[0].Direction, sink.Orders[0].Offset, sink.Orders[0].Volume));
        Assert.Equal(("SELL", "OPEN", 1L), (sink.Orders[1].Direction, sink.Orders[1].Offset, sink.Orders[1].Volume));
        Assert.Equal(-1, sink.Position("SHFE.rb2701"));
    }

    [Fact]
    public async Task ClampsTargetToMaxPosition()
    {
        var sink = new FakeSink();
        var engine = new StrategyExecutionEngine(new StrategyExecutionJournal());
        var records = await engine.ExecuteAsync(
            "s",
            Settings() with { MaxPosition = 2 },
            "A",
            [Target("SHFE.rb2701", 9)],
            "SHFE.rb2701",
            1_000,
            3_800,
            1,
            1,
            sink);

        Assert.Equal("Submitted", Assert.Single(records).Status);
        Assert.Equal(2, Assert.Single(sink.Orders).Volume);
    }

    [Fact]
    public async Task FailedOrderIsRecordedAndStopsRemainingLegs()
    {
        var sink = new FakeSink { FailAfter = 0 };
        sink.SetPosition("SHFE.rb2701", 2);
        var engine = new StrategyExecutionEngine(new StrategyExecutionJournal());
        var records = await engine.ExecuteAsync(
            "s", Settings(), "A", [Target("SHFE.rb2701", -1)], "SHFE.rb2701",
            1_000, 3_800, 1, 1, sink);

        var failed = Assert.Single(records);
        Assert.Equal("Failed", failed.Status);
        Assert.Empty(sink.Orders);
        Assert.Equal(1, sink.Attempts);
    }

    [Fact]
    public async Task PendingFromPreviousRunIsNeverResubmitted()
    {
        var sink = new FakeSink();
        var journal = new StrategyExecutionJournal();
        const string key = "s|A|SHFE.rb2701|1000|0|OPEN|0";
        Assert.True(journal.TryBegin(new StrategyExecutionRecord
        {
            Key = key,
            StrategyId = "s",
            AccountId = "A",
            TimeMs = 1_000,
            Symbol = "SHFE.rb2701",
            Side = "BUY",
            Offset = "OPEN",
            Quantity = 1,
            LimitPrice = 3_801,
            Status = "Pending",
        }));
        var engine = new StrategyExecutionEngine(journal);
        var records = await engine.ExecuteAsync(
            "s", Settings(), "A", [Target("SHFE.rb2701", 1)], "SHFE.rb2701",
            1_000, 3_800, 1, 1, sink);

        Assert.Equal("Duplicate", Assert.Single(records).Status);
        Assert.Empty(sink.Orders);
    }

    [Fact]
    public async Task ShadowModeDoesNotTouchSink()
    {
        var sink = new FakeSink { ThrowOnPosition = true };
        var engine = new StrategyExecutionEngine(new StrategyExecutionJournal());
        var records = await engine.ExecuteAsync(
            "s",
            new StrategyExecutionSettings { Mode = StrategyExecutionMode.Shadow },
            "A",
            [Target("SHFE.rb2701", 1)],
            "SHFE.rb2701",
            1_000,
            3_800,
            1,
            1,
            sink);

        Assert.Empty(records);
        Assert.Empty(sink.Orders);
    }

    [Fact]
    public async Task CancelAllReachesSinkOnce()
    {
        var sink = new FakeSink();
        var engine = new StrategyExecutionEngine(new StrategyExecutionJournal());
        var records = await engine.ExecuteAsync(
            "s", Settings(), "A",
            [new StrategyIntent(StrategyIntentKind.CancelAll, "SHFE.rb2701", 0)],
            "SHFE.rb2701", 1_000, 3_800, 1, 1, sink);

        Assert.Equal("Submitted", Assert.Single(records).Status);
        Assert.Equal(1, sink.CancelCalls);
    }

    private static StrategyExecutionSettings Settings() => new()
    {
        Mode = StrategyExecutionMode.Sim,
        AccountId = "A",
        MaxPosition = 5,
        AllowShort = true,
        PriceOffsetTicks = 1,
    };

    private static StrategyIntent Target(string symbol, double quantity) =>
        new(StrategyIntentKind.TargetPosition, symbol, quantity, "test");

    private sealed class FakeSink : IStrategyOrderSink
    {
        private readonly Dictionary<string, long> _positions = new(StringComparer.Ordinal);
        private readonly List<StrategyOrderRequest> _orders = [];

        public IReadOnlyList<StrategyOrderRequest> Orders => _orders;
        public int CancelCalls { get; private set; }
        public int Attempts { get; private set; }
        public int? FailAfter { get; init; }
        public bool ThrowOnPosition { get; init; }

        public void SetPosition(string symbol, long position) => _positions[symbol] = position;
        public long Position(string symbol) => _positions.GetValueOrDefault(symbol);

        public Task<long> GetNetPositionAsync(
            string accountId,
            string symbol,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnPosition) throw new InvalidOperationException("must not query");
            return Task.FromResult(Position(symbol));
        }

        public Task<string?> PlaceOrderAsync(
            string accountId,
            StrategyOrderRequest order,
            CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (FailAfter is { } limit && _orders.Count >= limit)
            {
                throw new InvalidOperationException("simulated rejection");
            }
            _orders.Add(order);
            SetPosition(
                order.Symbol,
                Position(order.Symbol)
                + (order.Direction == "BUY" ? order.Volume : -order.Volume));
            return Task.FromResult<string?>($"order-{_orders.Count}");
        }

        public Task CancelAllAsync(
            string accountId,
            string symbol,
            CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            return Task.CompletedTask;
        }
    }
}
