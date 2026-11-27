using System.Text.Json;
using TqSdk.Indicator.Contracts;

namespace TqSdk.Desktop;

/// <summary>一个用户指标插件的持久化状态。</summary>
internal sealed record PluginIndicatorConfig
{
    public string Id { get; init; } = "";
    public bool Enabled { get; init; }
    public Dictionary<string, double> Parameters { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 用户插件开关和参数。内置指标的参数仍由 <see cref="IndicatorSettings"/> 管理；
/// 这里只保存 host descriptor 中非 builtin.* 的插件。
/// </summary>
internal sealed record PluginIndicatorSettings
{
    public int SchemaVersion { get; init; } = 1;
    public List<PluginIndicatorConfig> Plugins { get; init; } = [];

    public static PluginIndicatorSettings Empty { get; } = new();

    public PluginIndicatorConfig? Find(string pluginId) =>
        Plugins.FirstOrDefault(plugin => string.Equals(plugin.Id, pluginId, StringComparison.Ordinal));

    public static Dictionary<string, double> DefaultParameters(IndicatorDescriptor descriptor) =>
        descriptor.Parameters.ToDictionary(
            parameter => parameter.Id,
            parameter => parameter.Default,
            StringComparer.Ordinal);

    public PluginIndicatorSettings Normalized(
        IReadOnlyDictionary<string, IndicatorDescriptor>? descriptors = null)
    {
        var normalized = new List<PluginIndicatorConfig>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in Plugins)
        {
            if (string.IsNullOrWhiteSpace(plugin.Id) || !seen.Add(plugin.Id)) continue;
            var config = plugin with { Parameters = new Dictionary<string, double>(StringComparer.Ordinal) };
            if (descriptors is not null && descriptors.TryGetValue(plugin.Id, out var descriptor))
            {
                foreach (var parameter in descriptor.Parameters)
                {
                    config.Parameters[parameter.Id] = Normalize(
                        parameter,
                        plugin.Parameters.TryGetValue(parameter.Id, out var value)
                            ? value
                            : parameter.Default);
                }
            }
            else
            {
                foreach (var pair in plugin.Parameters)
                {
                    if (double.IsFinite(pair.Value)) config.Parameters[pair.Key] = pair.Value;
                }
            }
            normalized.Add(config);
        }
        return this with { Plugins = normalized };
    }

    public PluginIndicatorSettings WithPlugin(
        IndicatorDescriptor descriptor,
        bool enabled,
        IReadOnlyDictionary<string, double>? parameters = null)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var parameter in descriptor.Parameters)
        {
            values[parameter.Id] = Normalize(
                parameter,
                parameters is not null && parameters.TryGetValue(parameter.Id, out var value)
                    ? value
                    : parameter.Default);
        }
        var updated = Plugins
            .Where(plugin => !string.Equals(plugin.Id, descriptor.Id, StringComparison.Ordinal))
            .Append(new PluginIndicatorConfig
            {
                Id = descriptor.Id,
                Enabled = enabled,
                Parameters = values,
            })
            .ToList();
        return this with { Plugins = updated };
    }

    private static double Normalize(IndicatorParameterDescriptor parameter, double value)
    {
        if (!double.IsFinite(value)) value = parameter.Default;
        value = Math.Clamp(value, parameter.Min, parameter.Max);
        return parameter.Kind switch
        {
            IndicatorParameterKind.Int => Math.Round(value),
            IndicatorParameterKind.Bool => value >= 0.5 ? 1 : 0,
            IndicatorParameterKind.Enum => Math.Round(value),
            _ => value,
        };
    }
}

internal sealed class PluginIndicatorSettingsStore
{
    public PluginIndicatorSettingsStore(string? path = null)
    {
        Path = path
            ?? Environment.GetEnvironmentVariable("TQSDK_PLUGIN_SETTINGS")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "plugin-indicators.json");
    }

    public string Path { get; }

    public PluginIndicatorSettings Load()
    {
        try
        {
            if (!File.Exists(Path)) return PluginIndicatorSettings.Empty;
            var loaded = JsonSerializer.Deserialize(
                File.ReadAllText(Path),
                DesktopJsonContext.Default.PluginIndicatorSettings);
            return (loaded ?? PluginIndicatorSettings.Empty).Normalized();
        }
        catch (Exception exception)
        {
            AppLog.Warn("Indicator", $"plugin settings load failed {Path}", exception);
            return PluginIndicatorSettings.Empty;
        }
    }

    public void Save(PluginIndicatorSettings settings)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = Path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    settings.Normalized(),
                    DesktopJsonContext.Default.PluginIndicatorSettings));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Indicator", $"plugin settings save failed {Path}", exception);
        }
    }
}
