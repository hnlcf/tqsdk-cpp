using System.Text.Json;

namespace TqSdk.Desktop;

/// <summary>
/// 主图/副图指标参数。所有值在保存和计算前都会经过 <see cref="Normalized"/>：
/// 周期裁剪到 1..500，BOLL 倍数裁剪到 0.1..10，并保证快线周期小于慢线。
/// </summary>
internal sealed record IndicatorSettings
{
    public int EmaFast { get; init; } = 20;
    public int EmaSlow { get; init; } = 60;
    public int BollPeriod { get; init; } = 20;
    public double BollMultiplier { get; init; } = 2.0;
    public int RsiPeriod { get; init; } = 14;
    public int MacdFast { get; init; } = 12;
    public int MacdSlow { get; init; } = 26;
    public int MacdSignal { get; init; } = 9;
    public int AtrPeriod { get; init; } = 14;
    public bool EmaOverlay { get; init; } = true;
    public bool BollOverlay { get; init; }
    public bool VolumePane { get; init; } = true;
    public bool RsiPane { get; init; } = true;
    public bool MacdPane { get; init; }
    public bool AtrPane { get; init; }

    public static IndicatorSettings Default { get; } = new();

    public IndicatorSettings Normalized()
    {
        var (emaFast, emaSlow) = OrderPeriods(EmaFast, EmaSlow);
        var (macdFast, macdSlow) = OrderPeriods(MacdFast, MacdSlow);

        return this with
        {
            EmaFast = emaFast,
            EmaSlow = emaSlow,
            BollPeriod = ClampPeriod(BollPeriod),
            BollMultiplier = Math.Round(
                Math.Clamp(double.IsFinite(BollMultiplier) ? BollMultiplier : 2.0, 0.1, 10.0), 1),
            RsiPeriod = ClampPeriod(RsiPeriod),
            MacdFast = macdFast,
            MacdSlow = macdSlow,
            MacdSignal = ClampPeriod(MacdSignal),
            AtrPeriod = ClampPeriod(AtrPeriod),
        };
    }

    private static int ClampPeriod(int value) => Math.Clamp(value, 1, 500);

    /// <summary>保证快线严格小于慢线；相等时优先拉开慢线，500 上限时回退快线。</summary>
    private static (int Fast, int Slow) OrderPeriods(int fast, int slow)
    {
        fast = ClampPeriod(fast);
        slow = ClampPeriod(slow);
        if (fast < slow) return (fast, slow);
        if (fast > slow) return (slow, fast);
        return fast < 500 ? (fast, fast + 1) : (fast - 1, fast);
    }
}

/// <summary>
/// 指标参数持久化。默认 ~/.local/share/tqsdk/board/indicators.json，
/// 可用 TQSDK_INDICATOR_SETTINGS 指向隔离文件；损坏文件回退默认值。
/// </summary>
internal sealed class IndicatorSettingsStore
{
    public IndicatorSettingsStore(string? path = null)
    {
        Path = path
            ?? Environment.GetEnvironmentVariable("TQSDK_INDICATOR_SETTINGS")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "indicators.json");
    }

    public string Path { get; }

    public IndicatorSettings Load()
    {
        try
        {
            if (!File.Exists(Path)) return IndicatorSettings.Default;
            var loaded = JsonSerializer.Deserialize(
                File.ReadAllText(Path),
                DesktopJsonContext.Default.IndicatorSettings);
            return (loaded ?? IndicatorSettings.Default).Normalized();
        }
        catch (Exception exception)
        {
            AppLog.Warn("Chart", $"indicator settings load failed {Path}", exception);
            return IndicatorSettings.Default;
        }
    }

    public void Save(IndicatorSettings settings)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = Path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(settings.Normalized(), DesktopJsonContext.Default.IndicatorSettings));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Chart", $"indicator settings save failed {Path}", exception);
        }
    }
}
