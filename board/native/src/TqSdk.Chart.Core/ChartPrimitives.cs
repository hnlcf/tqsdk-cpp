namespace TqSdk.Chart.Core;

public readonly record struct Bar(
    long TimeMs,
    double Open,
    double High,
    double Low,
    double Close,
    double Volume)
{
    public bool IsValid =>
        double.IsFinite(Open) && double.IsFinite(High) && double.IsFinite(Low)
        && double.IsFinite(Close) && High >= Low;
}

public readonly record struct ChartColor(byte R, byte G, byte B, byte A = 255)
{
    public static ChartColor FromHex(string hex)
    {
        if (hex.Length == 7 && hex[0] == '#')
        {
            return new ChartColor(
                Convert.ToByte(hex[1..3], 16),
                Convert.ToByte(hex[3..5], 16),
                Convert.ToByte(hex[5..7], 16));
        }
        throw new FormatException($"expected #RRGGBB, got {hex}");
    }

    public uint ToArgb() => ((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B;
}

/// <summary>
/// 图表配色。Desktop 客户端的实际配色由 AppTheme.Chart 统一提供；
/// 这里的 Dark/Light 是图表库的默认值，供 headless 测试和独立控件使用。
/// </summary>
public sealed record ChartTheme
{
    public ChartColor Background { get; init; } = ChartColor.FromHex("#0a1118");
    public ChartColor Panel { get; init; } = ChartColor.FromHex("#0d1620");
    public ChartColor Grid { get; init; } = ChartColor.FromHex("#182430");
    public ChartColor Border { get; init; } = ChartColor.FromHex("#22303d");
    public ChartColor Text { get; init; } = ChartColor.FromHex("#d8e1ea");
    public ChartColor Muted { get; init; } = ChartColor.FromHex("#7f909f");
    public ChartColor Up { get; init; } = ChartColor.FromHex("#f6465d");
    public ChartColor Down { get; init; } = ChartColor.FromHex("#00f1f1");
    public ChartColor Crosshair { get; init; } = ChartColor.FromHex("#9fb2c5");
    public ChartColor CrosshairLabel { get; init; } = ChartColor.FromHex("#26384a");
    public ChartColor Accent { get; init; } = ChartColor.FromHex("#4f8cff");
    /// <summary>主图最新价水平线；浅灰/灰白，避免抢指标颜色。</summary>
    public ChartColor LastPriceLine { get; init; } = ChartColor.FromHex("#c8d2dd");

    public static ChartTheme Dark { get; } = new();

    public static ChartTheme Light { get; } = new()
    {
        Background = ChartColor.FromHex("#f6f8fb"),
        Panel = ChartColor.FromHex("#ffffff"),
        Grid = ChartColor.FromHex("#e1e7ee"),
        Border = ChartColor.FromHex("#c9d3df"),
        Text = ChartColor.FromHex("#1c2733"),
        Muted = ChartColor.FromHex("#697887"),
        Up = ChartColor.FromHex("#d92d45"),
        Down = ChartColor.FromHex("#009e9e"),
        Crosshair = ChartColor.FromHex("#4c5f72"),
        CrosshairLabel = ChartColor.FromHex("#dce5ef"),
    };
}
