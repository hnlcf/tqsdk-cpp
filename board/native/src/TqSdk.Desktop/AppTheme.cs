using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using TqSdk.Chart.Core;
using TqSdk.Table;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>
/// 客户端主题（深色/浅色）。
///
/// 所有 XAML 与代码创建的控件都引用同一组 SolidColorBrush 实例；
/// 切换主题时原地修改 Color，已存在的控件无需重建即可重绘。
/// 同时更新 Fluent 的 ThemeVariant 以及 K 线/表格配色。
/// </summary>
internal static class AppTheme
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "tqsdk",
        "board",
        "ui.json");

    private static Application? _application;
    private static bool _initialized;

    public static SolidColorBrush Background { get; } = new(Color.Parse("#0a1118"));
    public static SolidColorBrush Surface { get; } = new(Color.Parse("#0d1620"));
    public static SolidColorBrush Panel { get; } = new(Color.Parse("#0c141d"));
    public static SolidColorBrush ChartBackground { get; } = new(Color.Parse("#0a1118"));
    public static SolidColorBrush PanelAlt { get; } = new(Color.Parse("#151c25"));
    public static SolidColorBrush Header { get; } = new(Color.Parse("#101a24"));
    public static SolidColorBrush HeaderActive { get; } = new(Color.Parse("#142235"));
    public static SolidColorBrush RowHover { get; } = new(Color.Parse("#12202e"));
    public static SolidColorBrush Border { get; } = new(Color.Parse("#1b2b3a"));
    public static SolidColorBrush BorderStrong { get; } = new(Color.Parse("#26384a"));
    public static SolidColorBrush Text { get; } = new(Color.Parse("#d8e1ea"));
    public static SolidColorBrush Muted { get; } = new(Color.Parse("#9fb2c5"));
    public static SolidColorBrush Subtle { get; } = new(Color.Parse("#697887"));
    public static SolidColorBrush Accent { get; } = new(Color.Parse("#4f8cff"));
    public static SolidColorBrush Gold { get; } = new(Color.Parse("#f0b90b"));
    public static SolidColorBrush Up { get; } = new(Color.Parse("#f6465d"));
    public static SolidColorBrush Down { get; } = new(Color.Parse("#0ecb81"));
    public static SolidColorBrush Button { get; } = new(Color.Parse("#172432"));
    public static SolidColorBrush ButtonHover { get; } = new(Color.Parse("#213447"));
    public static SolidColorBrush Input { get; } = new(Color.Parse("#0c141d"));
    /// <summary>策略未指定颜色时的指标线回退色板；集中管理以便主题测试通过。</summary>
    public static string[] StrategyPlotColors { get; } =
    [
        "#f0b90b",
        "#53b7ff",
        "#a78bfa",
        "#0ecb81",
        "#f6465d",
        "#fb8c00",
    ];

    public static SolidColorBrush OnAccent { get; } = new(Colors.White);
    public static SolidColorBrush GridLine { get; } = new(Color.Parse("#182430"));
    public static SolidColorBrush PanelSeparator { get; } = new(Color.Parse("#5a1f24"));
    public static SolidColorBrush UpFaint { get; } = new(Color.Parse("#29f6465d"));
    public static SolidColorBrush DownFaint { get; } = new(Color.Parse("#290ecb81"));

    public static bool IsLight { get; private set; }

    /// <summary>亮色主题用 Medium，避免 Inter 深色字在白色背景上显得过细。</summary>
    public static FontWeight UiFontWeight => IsLight ? FontWeight.Medium : FontWeight.Normal;

    /// <summary>全局 UI 字体：Latin 优先 Inter/Roboto，中文回退 Noto Sans CJK SC。</summary>
    public static FontFamily UiFontFamily { get; } =
        new("avares://TqSdk.Desktop/Assets/Fonts#Roboto, Inter, Noto Sans CJK SC");

    public static event Action? ThemeChanged;

    private static ChartTheme CreateChart(UiPalette palette) => new()
    {
        Background = ChartColor.FromHex(palette.ChartBackground),
        Panel = ChartColor.FromHex(palette.ChartPanel),
        Grid = ChartColor.FromHex(palette.ChartGrid),
        Border = ChartColor.FromHex(palette.ChartBorder),
        Text = ChartColor.FromHex(palette.ChartText),
        Muted = ChartColor.FromHex(palette.ChartMuted),
        Up = ChartColor.FromHex(palette.ChartUp),
        Down = ChartColor.FromHex(palette.ChartDown),
        Crosshair = ChartColor.FromHex(palette.ChartCrosshair),
        CrosshairLabel = ChartColor.FromHex(palette.ChartCrosshairLabel),
        Accent = ChartColor.FromHex(palette.ChartAccent),
        LastPriceLine = ChartColor.FromHex(palette.ChartLastPrice),
    };

    private static readonly ChartTheme DarkChart = CreateChart(UiTokens.Dark);
    private static readonly ChartTheme LightChart = CreateChart(UiTokens.Light);

    public static ChartTheme Chart => IsLight ? LightChart : DarkChart;

    public static TableTheme TableTheme { get; } =
        new(Text, Muted, Accent, Up, Down, PanelAlt);

    public static ChartColor EmaFast => ChartColor.FromHex(UiTokens.Indicators.EmaFast(IsLight));
    public static ChartColor EmaSlow => ChartColor.FromHex(UiTokens.Indicators.EmaSlow(IsLight));
    public static ChartColor Oscillator => ChartColor.FromHex(UiTokens.Indicators.Oscillator(IsLight));
    public static ChartColor Band => ChartColor.FromHex(UiTokens.Indicators.Band(IsLight));
    public static ChartColor MacdDif => ChartColor.FromHex(UiTokens.Indicators.MacdDif(IsLight));
    public static ChartColor MacdDea => ChartColor.FromHex(UiTokens.Indicators.MacdDea(IsLight));
    public static ChartColor IntradayAverage => ChartColor.FromHex(UiTokens.Indicators.IntradayAverage(IsLight));
    public static ChartColor AtrLine => ChartColor.FromHex(UiTokens.Indicators.AtrLine(IsLight));

    public static void Initialize(Application application)
    {
        if (_initialized) return;
        _initialized = true;
        _application = application;
        RegisterResources(application.Resources);
        IsLight = LoadPreference();
        ApplyBrushColors(IsLight);
        application.RequestedThemeVariant = IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    public static void Toggle() => SetLight(!IsLight);

    public static void SetLight(bool light)
    {
        if (!_initialized)
        {
            IsLight = light;
            return;
        }
        if (IsLight == light) return;
        IsLight = light;
        ApplyBrushColors(light);
        AppLog.Info("Theme", light ? "switched to light" : "switched to dark");
        if (_application is not null)
        {
            _application.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        }
        SavePreference(light);
        ThemeChanged?.Invoke();
    }

    private static void RegisterResources(IResourceDictionary resources)
    {
        resources["TqFontFamily"] = UiFontFamily;
        resources["TqBackground"] = Background;
        resources["TqSurface"] = Surface;
        resources["TqPanel"] = Panel;
        resources["TqChartBackground"] = ChartBackground;
        resources["TqPanelAlt"] = PanelAlt;
        resources["TqHeader"] = Header;
        resources["TqHeaderActive"] = HeaderActive;
        resources["TqRowHover"] = RowHover;
        resources["TqBorder"] = Border;
        resources["TqBorderStrong"] = BorderStrong;
        resources["TqText"] = Text;
        resources["TqMuted"] = Muted;
        resources["TqSubtle"] = Subtle;
        resources["TqAccent"] = Accent;
        resources["TqGold"] = Gold;
        resources["TqUp"] = Up;
        resources["TqDown"] = Down;
        resources["TqButton"] = Button;
        resources["TqButtonHover"] = ButtonHover;
        resources["TqInput"] = Input;
        resources["TqOnAccent"] = OnAccent;
        resources["TqGrid"] = GridLine;
        resources["TqPanelSeparator"] = PanelSeparator;

        // 字号、控件与窗口尺寸的唯一来源（XAML 通过 StaticResource 引用）。
        resources["TqFontMicro"] = UiTokens.Fonts.Micro;
        resources["TqFontCaption"] = UiTokens.Fonts.Caption;
        resources["TqFontLabel"] = UiTokens.Fonts.Label;
        resources["TqFontBody"] = UiTokens.Fonts.Body;
        resources["TqFontSubtitle"] = UiTokens.Fonts.Subtitle;
        resources["TqFontSection"] = UiTokens.Fonts.Section;
        resources["TqFontTitle"] = UiTokens.Fonts.Title;
        resources["TqFontPrice"] = UiTokens.Fonts.Price;
        resources["TqWindowWidth"] = UiTokens.Sizes.WindowWidth;
        resources["TqWindowHeight"] = UiTokens.Sizes.WindowHeight;
        resources["TqWindowMinWidth"] = UiTokens.Sizes.WindowMinWidth;
        resources["TqWindowMinHeight"] = UiTokens.Sizes.WindowMinHeight;
        resources["TqControlHeight"] = UiTokens.Sizes.ControlHeight;
        resources["TqSmallControlHeight"] = UiTokens.Sizes.SmallControlHeight;
        resources["TqTableRowHeight"] = UiTokens.Sizes.TableRowHeight;
        resources["TqTableHeaderHeight"] = UiTokens.Sizes.TableHeaderHeight;
        resources["TqTabHeight"] = UiTokens.Sizes.TabHeight;
        resources["TqToolbarHeight"] = UiTokens.Sizes.ToolbarHeight;
    }

    private static void ApplyBrushColors(bool light)
    {
        var palette = light ? UiTokens.Light : UiTokens.Dark;
        Set(Background, palette.Background);
        Set(Surface, palette.Surface);
        Set(Panel, palette.Panel);
        Set(ChartBackground, palette.ChartBackground);
        Set(PanelAlt, palette.PanelAlt);
        Set(Header, palette.Header);
        Set(HeaderActive, palette.HeaderActive);
        Set(RowHover, palette.RowHover);
        Set(Border, palette.Border);
        Set(BorderStrong, palette.BorderStrong);
        Set(Text, palette.Text);
        Set(Muted, palette.Muted);
        Set(Subtle, palette.Subtle);
        Set(Accent, palette.Accent);
        Set(Gold, palette.Gold);
        Set(Up, palette.Up);
        Set(Down, palette.Down);
        Set(Button, palette.Button);
        Set(ButtonHover, palette.ButtonHover);
        Set(Input, palette.Input);
        Set(GridLine, palette.GridLine);
        Set(PanelSeparator, palette.PanelSeparator);
        SetFaint(UpFaint, Up.Color);
        SetFaint(DownFaint, Down.Color);
    }

    private static void SetFaint(SolidColorBrush brush, Color color)
    {
        var faint = Color.FromArgb(41, color.R, color.G, color.B);
        if (brush.Color != faint) brush.Color = faint;
    }

    private static void Set(SolidColorBrush brush, string hex)
    {
        var color = Color.Parse(hex);
        if (brush.Color != color) brush.Color = color;
    }

    private static bool LoadPreference()
    {
        var environment = Environment.GetEnvironmentVariable("TQSDK_THEME");
        if (string.Equals(environment, "light", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(environment, "dark", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            if (!File.Exists(SettingsPath)) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            return document.RootElement.TryGetProperty("theme", out var theme)
                   && string.Equals(theme.GetString(), "light", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void SavePreference(bool light)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = SettingsPath + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    new ThemePreference { Theme = light ? "light" : "dark" },
                    DesktopJsonContext.Default.ThemePreference));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        catch
        {
            // 主题偏好写失败不影响当前会话。
        }
    }
}
