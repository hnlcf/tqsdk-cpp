using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using TqSdk.Chart.Core;
using TqSdk.Table;

namespace TqSdk.Desktop;

/// <summary>
/// 客户端主题（深色/浅色）。
///
/// 所有 XAML 与代码创建的控件都引用同一组 SolidColorBrush 实例；
/// 切换主题时原地修改 Color，已存在的控件无需重建即可重绘。
/// 同时更新 Fluent 的 ThemeVariant 与 Dock 的主题资源，以及 K 线配色。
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

    private static readonly ChartTheme DarkChart = new()
    {
        Background = ChartColor.FromHex("#0a1118"),
        Panel = ChartColor.FromHex("#0d1620"),
        Grid = ChartColor.FromHex("#182430"),
        Border = ChartColor.FromHex("#22303d"),
        Text = ChartColor.FromHex("#d8e1ea"),
        Muted = ChartColor.FromHex("#7f909f"),
        Up = ChartColor.FromHex("#f6465d"),
        Down = ChartColor.FromHex("#00f1f1"),
        Crosshair = ChartColor.FromHex("#9fb2c5"),
        CrosshairLabel = ChartColor.FromHex("#26384a"),
        Accent = ChartColor.FromHex("#4f8cff"),
        LastPriceLine = ChartColor.FromHex("#c8d2dd"),
    };

    private static readonly ChartTheme LightChart = new()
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
        Accent = ChartColor.FromHex("#2563eb"),
        LastPriceLine = ChartColor.FromHex("#5f6f80"),
    };

    public static ChartTheme Chart => IsLight ? LightChart : DarkChart;

    public static TableTheme TableTheme { get; } =
        new(Text, Muted, Accent, Up, Down, PanelAlt);

    public static ChartColor EmaFast => ChartColor.FromHex(IsLight ? "#a76100" : "#f0b90b");
    public static ChartColor EmaSlow => ChartColor.FromHex(IsLight ? "#2563eb" : "#53b7ff");
    public static ChartColor Oscillator => ChartColor.FromHex(IsLight ? "#7c3aed" : "#a78bfa");
    public static ChartColor Band => ChartColor.FromHex(IsLight ? "#7c8a9a" : "#7f909f");
    public static ChartColor MacdDif => ChartColor.FromHex(IsLight ? "#a76100" : "#f0b90b");
    public static ChartColor MacdDea => ChartColor.FromHex(IsLight ? "#2563eb" : "#53b7ff");
    public static ChartColor IntradayAverage => ChartColor.FromHex(IsLight ? "#a76100" : "#f0b90b");
    public static ChartColor AtrLine => ChartColor.FromHex(IsLight ? "#7c3aed" : "#a78bfa");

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

        // Dock 主题资源也指向同一组画刷，切换时随 Color 变化。
        resources["DockThemeBackgroundBrush"] = Background;
        resources["DockThemeForegroundBrush"] = Text;
        resources["DockThemeAccentBrush"] = Accent;
        resources["DockThemeBorderLowBrush"] = Border;
        resources["DockThemeControlBackgroundBrush"] = Panel;
        resources["DockSurfaceWorkbenchBrush"] = Background;
        resources["DockSurfacePanelBrush"] = Panel;
        resources["DockSurfaceHeaderBrush"] = Header;
        resources["DockSurfaceHeaderActiveBrush"] = HeaderActive;
        resources["DockSurfaceSidebarBrush"] = Surface;
        resources["DockTabBackgroundBrush"] = Panel;
        resources["DockTabActiveBackgroundBrush"] = HeaderActive;
        resources["DockTabForegroundBrush"] = Muted;
        resources["DockTabSelectedForegroundBrush"] = Text;
        resources["DockTabHoverBackgroundBrush"] = ButtonHover;
        resources["DockDocumentTabStripBackgroundBrush"] = Surface;
        resources["DockTabActiveIndicatorBrush"] = Accent;
        resources["DockSeparatorBrush"] = Border;
        resources["DockSplitterIdleBrush"] = Border;
        resources["DockSplitterHoverBrush"] = Accent;
        resources["DockSplitterDragBrush"] = Accent;
        resources["DockBorderSubtleBrush"] = Border;
        resources["DockBorderStrongBrush"] = BorderStrong;
        resources["DockChromeButtonForegroundBrush"] = Muted;
        resources["DockChromeButtonHoverBackgroundBrush"] = ButtonHover;
    }

    private static void ApplyBrushColors(bool light)
    {
        Set(Background, light ? "#f3f6fa" : "#0a1118");
        Set(Surface, light ? "#ffffff" : "#0d1620");
        Set(Panel, light ? "#ffffff" : "#0c141d");
        Set(PanelAlt, light ? "#eef3f8" : "#151c25");
        Set(Header, light ? "#eef3f8" : "#101a24");
        Set(HeaderActive, light ? "#e1e9f2" : "#142235");
        Set(RowHover, light ? "#e8f0f8" : "#12202e");
        Set(Border, light ? "#d6dfe9" : "#1b2b3a");
        Set(BorderStrong, light ? "#b9c7d6" : "#26384a");
        Set(Text, light ? "#18232f" : "#d8e1ea");
        Set(Muted, light ? "#4e5f70" : "#9fb2c5");
        Set(Subtle, light ? "#6f7d8c" : "#697887");
        Set(Accent, light ? "#2563eb" : "#4f8cff");
        Set(Gold, light ? "#a86800" : "#f0b90b");
        Set(Up, light ? "#d92d45" : "#f6465d");
        Set(Down, light ? "#0a9e63" : "#0ecb81");
        Set(Button, light ? "#e8eef5" : "#172432");
        Set(ButtonHover, light ? "#dbe5f0" : "#213447");
        Set(Input, light ? "#ffffff" : "#0c141d");
        Set(GridLine, light ? "#e5ebf2" : "#182430");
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
