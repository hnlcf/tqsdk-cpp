using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;
using TqSdk.Desktop;

namespace TqSdk.Desktop.Tests;

public sealed class StrategyWorkbenchStoreTests
{
    [Fact]
    public void RoundTripsPreferencesIncludingExecutionAndRange()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"tq-strategy-state-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(directory, "state.json");
            var store = new StrategyWorkbenchStore(path);
            var preferences = new StrategyWorkbenchPreferences
            {
                SelectedDescriptorId = "builtin.sma-cross",
                SelectedPeriodNs = StrategyWorkbenchState.Periods[2].DurationNs,
                BacktestReplayMs = 100,
                Strategies =
                [
                    new StrategyPreference
                    {
                        StrategyId = "builtin.sma-cross",
                        Contract = "SHFE.rb2701",
                        Parameters = new Dictionary<string, double> { ["fast"] = 2, ["slow"] = 3 },
                        Execution = new StrategyExecutionSettings
                        {
                            Mode = StrategyExecutionMode.Live,
                            AccountId = "ctp-a",
                            MaxPosition = 0,
                            AllowShort = false,
                        },
                        BacktestStartMs = 1_700_000_000_000,
                        BacktestEndMs = 1_700_100_000_000,
                        BacktestInitialCapital = 20_000_000,
                    },
                ],
            };

            store.Save(preferences);
            var loaded = store.Load();

            Assert.Equal("builtin.sma-cross", loaded.SelectedDescriptorId);
            Assert.Equal(100, loaded.BacktestReplayMs);
            var strategy = Assert.Single(loaded.Strategies);
            Assert.Equal("SHFE.rb2701", strategy.Contract);
            Assert.Equal(2, strategy.Parameters["fast"]);
            Assert.Equal(StrategyExecutionMode.Live, strategy.Execution!.Mode);
            Assert.Equal("ctp-a", strategy.Execution.AccountId);
            Assert.Equal(0, strategy.Execution.MaxPosition);
            Assert.False(strategy.Execution.AllowShort);
            Assert.Equal(20_000_000, strategy.BacktestInitialCapital);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingOrCorruptFileReturnsDefaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"tq-strategy-state-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "state.json");
            var store = new StrategyWorkbenchStore(path);
            Assert.Equal(20, store.Load().BacktestReplayMs);
            File.WriteAllText(path, "{ broken");
            Assert.Equal(20, store.Load().BacktestReplayMs);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
