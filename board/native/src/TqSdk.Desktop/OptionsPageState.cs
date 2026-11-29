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
    /// <summary>2 = 新增自动 3:1 宽度与组合腿；旧文件迁移到自动宽度。</summary>
    public int SchemaVersion { get; set; } = 1;
    public double TopRatio { get; set; } = UiTokens.OptionsPage.TopRatio;
    public double QuoteWidth { get; set; } = UiTokens.OptionsPage.PayoffWidth;
    public double ChartRatio { get; set; } = UiTokens.OptionsPage.ChartRatio;
    public string? Exchange { get; set; }
    public string? Product { get; set; }
    public string? Underlying { get; set; }
    public int PeriodIndex { get; set; } = UiTokens.OptionsPage.PeriodIndex;
    /// <summary>期权链加载/订阅的最近行权价档位数，避免一次订阅整条链。</summary>
    public int StrikeRange { get; set; } = 60;
    /// <summary>T 型报价是否显示 Vega/Theta/Gamma/Delta 列。</summary>
    public bool ShowGreeks { get; set; } = true;
    /// <summary>T 型报价 CALL 侧的列顺序；PUT 侧自动镜像。</summary>
    public static readonly string[] DefaultOptionColumns =
        ["vega", "theta", "gamma", "delta", "oi", "volume", "iv", "change", "last"];
    public List<string> OptionColumns { get; set; } = [];
    public List<string> HiddenOptionColumns { get; set; } = [];
    /// <summary>紧凑行高与更小字号。</summary>
    public bool CompactRows { get; set; }
    public double PayoffRange { get; set; } = UiTokens.OptionsPage.PayoffRange;
    public double PayoffIv { get; set; } = UiTokens.OptionsPage.PayoffIv;
    public double PayoffDays { get; set; } = UiTokens.OptionsPage.PayoffDays;
    /// <summary>T 型报价中已勾选的组合腿；只在当前 Underlying 下恢复。</summary>
    public List<OptionLegState> SelectedLegs { get; set; } = [];

    public OptionsPageState Normalized()
    {
        var order = (OptionColumns ?? [])
            .Where(DefaultOptionColumns.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var key in DefaultOptionColumns)
        {
            if (!order.Contains(key)) order.Add(key);
        }
        var hidden = (HiddenOptionColumns ?? [])
            .Where(DefaultOptionColumns.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        if (SchemaVersion < 3 && !ShowGreeks)
        {
            foreach (var key in DefaultOptionColumns.Take(4)) hidden.Add(key);
        }
        return new OptionsPageState
        {
            SchemaVersion = 3,
            TopRatio = Math.Clamp(double.IsFinite(TopRatio) ? TopRatio : UiTokens.OptionsPage.TopRatio, 0.25, 0.8),
            QuoteWidth = double.IsFinite(QuoteWidth) && QuoteWidth > 1
            ? Math.Clamp(QuoteWidth, UiTokens.OptionsPage.PayoffMinWidth, UiTokens.OptionsPage.PayoffMaxWidth)
            : 0,
            ChartRatio = Math.Clamp(double.IsFinite(ChartRatio) ? ChartRatio : UiTokens.OptionsPage.ChartRatio, 0.25, 0.75),
            Exchange = Exchange,
            Product = Product,
            Underlying = Underlying,
            PeriodIndex = Math.Clamp(PeriodIndex, 0, 5),
            StrikeRange = Math.Clamp(StrikeRange, 10, 120),
            ShowGreeks = ShowGreeks,
            OptionColumns = order,
            HiddenOptionColumns = hidden
            .OrderBy(key => Array.IndexOf(DefaultOptionColumns, key))
            .ToList(),
            CompactRows = CompactRows,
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
            if (!File.Exists(Path)) return new OptionsPageState().Normalized();
            var state = JsonSerializer.Deserialize(
                File.ReadAllText(Path),
                DesktopJsonContext.Default.OptionsPageState) ?? new OptionsPageState();
            // 旧文件没有 schemaVersion；把旧版固定 380/430px 迁移到新的 3:1 自动宽度。
            if (state.SchemaVersion < 2) state.QuoteWidth = 0;
            return state.Normalized();
        }
        catch (Exception exception)
        {
            AppLog.Warn("Options", $"page state load failed {Path}", exception);
            return new OptionsPageState().Normalized();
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
