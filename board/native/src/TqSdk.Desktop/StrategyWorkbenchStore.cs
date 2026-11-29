using System.Text.Json;
using TqSdk.Strategy.Trading;

namespace TqSdk.Desktop;

/// <summary>策略页配置持久化：合约、参数、周期、模式、回测区间/资金/速度。</summary>
internal sealed class StrategyWorkbenchPreferences
{
    public int SchemaVersion { get; set; } = 1;
    public string? SelectedDescriptorId { get; set; }
    public long SelectedPeriodNs { get; set; } = StrategyWorkbenchState.Periods[0].DurationNs;
    public int BacktestReplayMs { get; set; } = 20;
    public List<StrategyPreference> Strategies { get; set; } = [];
}

internal sealed class StrategyPreference
{
    public string StrategyId { get; set; } = "";
    public string? Contract { get; set; }
    public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.Ordinal);
    public StrategyExecutionSettings? Execution { get; set; }
    public long? BacktestStartMs { get; set; }
    public long? BacktestEndMs { get; set; }
    public double BacktestInitialCapital { get; set; } = 10_000_000;
}

internal sealed class StrategyWorkbenchStore
{
    public StrategyWorkbenchStore(string? path = null)
    {
        Path = path
               ?? Environment.GetEnvironmentVariable("TQSDK_STRATEGY_STATE_PATH")
               ?? System.IO.Path.Combine(
                   Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                   "tqsdk",
                   "board",
                   "strategy-workbench.json");
    }

    public string Path { get; }

    public StrategyWorkbenchPreferences Load()
    {
        try
        {
            if (!File.Exists(Path)) return new StrategyWorkbenchPreferences();
            var loaded = JsonSerializer.Deserialize(
                File.ReadAllText(Path),
                DesktopJsonContext.Default.StrategyWorkbenchPreferences);
            if (loaded is null) return new StrategyWorkbenchPreferences();
            loaded.Strategies ??= [];
            return loaded;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Strategy", "strategy workbench state load failed", exception);
            return new StrategyWorkbenchPreferences();
        }
    }

    public void Save(StrategyWorkbenchPreferences preferences)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = Path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    preferences,
                    DesktopJsonContext.Default.StrategyWorkbenchPreferences));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Strategy", "strategy workbench state save failed", exception);
        }
    }
}
