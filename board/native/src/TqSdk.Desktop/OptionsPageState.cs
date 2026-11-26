using System.Text.Json;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>期权组合中的一条腿；数量与买/卖方向需要在重启后恢复。</summary>
internal sealed class OptionLegState
{
    public string InstrumentId { get; set; } = "";
    public bool IsLong { get; set; } = true;
    public int Quantity { get; set; } = 1;
}

/// <summary>期权页布局、三级选择、周期、收益曲线参数与已勾选组合的本地状态。</summary>
internal sealed class OptionsPageState
{
    public double TopRatio { get; set; } = UiTokens.OptionsPage.TopRatio;
    public double QuoteWidth { get; set; } = UiTokens.OptionsPage.PayoffWidth;
    public double ChartRatio { get; set; } = UiTokens.OptionsPage.ChartRatio;
    public string? Exchange { get; set; }
    public string? Product { get; set; }
    public string? Underlying { get; set; }
    public int PeriodIndex { get; set; } = UiTokens.OptionsPage.PeriodIndex;
    public double PayoffRange { get; set; } = UiTokens.OptionsPage.PayoffRange;
    public double PayoffIv { get; set; } = UiTokens.OptionsPage.PayoffIv;
    public double PayoffDays { get; set; } = UiTokens.OptionsPage.PayoffDays;
    /// <summary>T 型报价中已勾选的组合腿；只在当前 Underlying 下恢复。</summary>
    public List<OptionLegState> SelectedLegs { get; set; } = [];

    public OptionsPageState Normalized() => new()
    {
        TopRatio = Math.Clamp(double.IsFinite(TopRatio) ? TopRatio : UiTokens.OptionsPage.TopRatio, 0.25, 0.8),
        QuoteWidth = Math.Clamp(double.IsFinite(QuoteWidth) ? QuoteWidth : UiTokens.OptionsPage.PayoffWidth, 240, 700),
        ChartRatio = Math.Clamp(double.IsFinite(ChartRatio) ? ChartRatio : UiTokens.OptionsPage.ChartRatio, 0.25, 0.75),
        Exchange = Exchange,
        Product = Product,
        Underlying = Underlying,
        PeriodIndex = Math.Clamp(PeriodIndex, 0, 5),
        PayoffRange = Math.Clamp(double.IsFinite(PayoffRange) ? PayoffRange : UiTokens.OptionsPage.PayoffRange, 5, 80),
        PayoffIv = Math.Clamp(double.IsFinite(PayoffIv) ? PayoffIv : UiTokens.OptionsPage.PayoffIv, 1, 500),
        PayoffDays = Math.Clamp(double.IsFinite(PayoffDays) ? PayoffDays : UiTokens.OptionsPage.PayoffDays, 0, 3650),
        SelectedLegs = (SelectedLegs ?? [])
            .Where(leg => !string.IsNullOrWhiteSpace(leg.InstrumentId))
            .GroupBy(leg => leg.InstrumentId.Trim(), StringComparer.Ordinal)
            .Select(group => new OptionLegState
            {
                InstrumentId = group.Key,
                IsLong = group.First().IsLong,
                Quantity = Math.Clamp(group.First().Quantity, 1, 999),
            })
            .Take(32)
            .ToList(),
    };
}

internal sealed class OptionsPageStateStore
{
    public OptionsPageStateStore(string? path = null)
    {
        Path = path
            ?? Environment.GetEnvironmentVariable("TQSDK_OPTIONS_PAGE_PATH")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk", "board", "options-page.json");
    }

    public string Path { get; }

    public OptionsPageState Load()
    {
        try
        {
            if (!File.Exists(Path)) return new OptionsPageState();
            return (JsonSerializer.Deserialize(
                File.ReadAllText(Path),
                DesktopJsonContext.Default.OptionsPageState) ?? new OptionsPageState()).Normalized();
        }
        catch (Exception exception)
        {
            AppLog.Warn("Options", $"page state load failed {Path}", exception);
            return new OptionsPageState();
        }
    }

    public void Save(OptionsPageState state)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = Path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(state.Normalized(), DesktopJsonContext.Default.OptionsPageState));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Options", $"page state save failed {Path}", exception);
        }
    }
}
