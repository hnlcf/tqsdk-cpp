using TqSdk.Host.Contracts;
using TqSdk.IndicatorHost.Client;

namespace TqSdk.Desktop;

internal enum PluginKind
{
    Indicator,
    Strategy,
}

internal sealed record PluginFileEntry(
    PluginKind Kind,
    string DllPath,
    string FileName,
    string? PluginId,
    string? Version,
    bool HasManifest,
    bool HasSignature,
    bool Allowed,
    string? TrustError,
    string Sha256);

/// <summary>指标/策略共用插件目录扫描、信任 allowlist、卸载与清单生成。</summary>
internal sealed class PluginManagerService
{
    public static string IndicatorDirectory =>
        Environment.GetEnvironmentVariable("TQSDK_INDICATOR_PLUGINS")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugins",
            "indicators");

    public static string StrategyDirectory =>
        Environment.GetEnvironmentVariable("TQSDK_STRATEGY_PLUGINS")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugins",
            "strategies");

    public PluginTrustPolicy Policy { get; private set; } = PluginTrustPolicy.Load();

    public string DirectoryFor(PluginKind kind) =>
        kind == PluginKind.Indicator ? IndicatorDirectory : StrategyDirectory;

    public void ReloadPolicy() => Policy = PluginTrustPolicy.Load();

    public IReadOnlyList<PluginFileEntry> Scan(PluginKind kind)
    {
        var directory = DirectoryFor(kind);
        if (!Directory.Exists(directory)) return [];
        var entries = new List<PluginFileEntry>();
        foreach (var path in Directory
                     .EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var decision = Policy.Check(path);
                var manifest = decision.Manifest;
                entries.Add(new PluginFileEntry(
                    kind,
                    path,
                    Path.GetFileName(path),
                    manifest?.PluginId,
                    manifest?.Version,
                    manifest is not null,
                    decision.HasSignature,
                    decision.Allowed,
                    decision.Error,
                    IndicatorPluginManifest.Sha256Hex(path)));
            }
            catch (Exception exception)
            {
                entries.Add(new PluginFileEntry(
                    kind, path, Path.GetFileName(path), null, null, false, false, false,
                    exception.Message, ""));
            }
        }
        return entries;
    }

    public void Trust(PluginFileEntry entry)
    {
        var decision = Policy.Check(entry.DllPath);
        var manifest = decision.Manifest
                       ?? throw new InvalidOperationException("插件缺少清单，无法加入信任 allowlist");
        Policy.TrustPlugin(manifest.PluginId, manifest.DllSha256);
        Policy.Save();
        ReloadPolicy();
    }

    public void Remove(PluginFileEntry entry)
    {
        foreach (var path in new[]
                 {
                     entry.DllPath,
                     IndicatorPluginManifest.PathForDll(entry.DllPath),
                     Path.ChangeExtension(entry.DllPath, ".pdb"),
                 })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // DLL 仍被 host 占用时保留文件，由用户重试。
            }
        }
    }

    public Task<IndicatorCompileResultDto> GenerateManifestAsync(PluginFileEntry entry) =>
        entry.Kind == PluginKind.Indicator
            ? IndicatorCompilerProcess.InstallDllAsync(
                entry.DllPath,
                new IndicatorCompilerOptions { PluginDirectory = IndicatorDirectory })
            : IndicatorCompilerProcess.InstallStrategyDllAsync(
                entry.DllPath,
                StrategyDirectory);
}
