using System.Text.Json.Serialization;

namespace TqSdk.Desktop;

/// <summary>窗口/页面/主题等本地配置的 AOT 安全 JSON 元数据。</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WindowPlacement))]
[JsonSerializable(typeof(WorkspaceIndex))]
[JsonSerializable(typeof(Dictionary<string, double[]>))]
[JsonSerializable(typeof(ThemePreference))]
[JsonSerializable(typeof(IndicatorSettings))]
[JsonSerializable(typeof(PluginIndicatorSettings))]
[JsonSerializable(typeof(ChartDrawingState))]
[JsonSerializable(typeof(OptionsPageState))]
[JsonSerializable(typeof(StrategyWorkbenchPreferences))]
internal partial class DesktopJsonContext : JsonSerializerContext;

/// <summary>自选文件保持历史 PascalCase 字段，单独生成上下文避免破坏旧文件。</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WatchlistState))]
[JsonSerializable(typeof(List<WatchlistEntry>))]
internal partial class WatchlistJsonContext : JsonSerializerContext;

internal sealed class ThemePreference
{
    public string Theme { get; set; } = "dark";
}
