using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TqSdk.Host.Contracts;

public sealed record PluginTrustDecision(
    bool Allowed,
    IndicatorPluginManifest? Manifest,
    string? Error,
    bool HasSignature);

/// <summary>
/// 指标与策略共用的插件信任策略。默认允许本地未签名插件（开发）；
/// 严格模式可要求清单、哈希 allowlist 或 ECDSA 签名。
/// 这不是 OS 沙箱。
/// </summary>
public sealed class PluginTrustPolicy
{
    public int SchemaVersion { get; init; } = 1;
    public bool AllowUnsigned { get; init; } = true;
    public bool RequireManifest { get; init; }
    public bool RequireSignature { get; init; }
    public List<TrustedPlugin> TrustedPlugins { get; set; } = [];
    public List<TrustedKey> TrustedKeys { get; set; } = [];

    [JsonIgnore]
    public string Path { get; private set; } = DefaultPath;

    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("TQSDK_PLUGIN_TRUST")
        ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugin-trust.json");

    public static PluginTrustPolicy Load(string? path = null)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
            if (!File.Exists(target)) return new PluginTrustPolicy { Path = target };
            var policy = JsonSerializer.Deserialize(
                             File.ReadAllText(target),
                             PluginTrustJsonContext.Default.PluginTrustPolicy)
                         ?? new PluginTrustPolicy();
            policy.Path = target;
            policy.TrustedPlugins ??= [];
            policy.TrustedKeys ??= [];
            return policy;
        }
        catch
        {
            // 损坏的策略文件保持默认本地未签名策略，避免 UI 完全不可用；
            // 传入严格参数的任务仍会 fail closed。
            return new PluginTrustPolicy();
        }
    }

    public PluginTrustDecision Check(string dllPath)
    {
        var manifestPath = IndicatorPluginManifest.PathForDll(dllPath);
        if (!File.Exists(manifestPath))
        {
            return RequireManifest
                ? new PluginTrustDecision(false, null, "plugin manifest missing", false)
                : new PluginTrustDecision(
                    AllowUnsigned,
                    null,
                    AllowUnsigned ? null : "unsigned plugin rejected",
                    false);
        }

        IndicatorPluginManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(
                           File.ReadAllText(manifestPath),
                           IndicatorJsonContext.Default.IndicatorPluginManifest)
                       ?? throw new InvalidDataException("empty manifest");
        }
        catch (Exception exception)
        {
            return new PluginTrustDecision(
                false, null, "invalid plugin manifest: " + exception.Message, false);
        }

        if (manifest.SchemaVersion != IndicatorPluginManifest.CurrentSchemaVersion)
        {
            return new PluginTrustDecision(
                false, manifest, "unsupported manifest schema", false);
        }
        var actualHash = IndicatorPluginManifest.Sha256Hex(dllPath);
        if (!string.Equals(actualHash, manifest.DllSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new PluginTrustDecision(
                false, manifest, "plugin DLL hash mismatch", false);
        }
        if ((TrustedPlugins ?? []).Any(item =>
                string.Equals(item.PluginId, manifest.PluginId, StringComparison.Ordinal)
                && string.Equals(item.DllSha256, actualHash, StringComparison.OrdinalIgnoreCase)))
        {
            return new PluginTrustDecision(
                true, manifest, null, !string.IsNullOrWhiteSpace(manifest.Signature));
        }

        var hasSignature = !string.IsNullOrWhiteSpace(manifest.Signature);
        if (hasSignature)
        {
            var key = (TrustedKeys ?? []).FirstOrDefault(item =>
                string.Equals(item.KeyId, manifest.KeyId, StringComparison.Ordinal));
            if (key is null)
            {
                return new PluginTrustDecision(
                    false, manifest, $"untrusted signing key {manifest.KeyId}", true);
            }
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(key.PublicKeyPem);
                var signature = Convert.FromBase64String(manifest.Signature!);
                if (!ecdsa.VerifyData(
                        IndicatorPluginManifest.SigningBytes(manifest),
                        signature,
                        HashAlgorithmName.SHA256))
                {
                    return new PluginTrustDecision(
                        false, manifest, "plugin signature invalid", true);
                }
            }
            catch (Exception exception)
            {
                return new PluginTrustDecision(
                    false,
                    manifest,
                    "plugin signature verification failed: " + exception.Message,
                    true);
            }
            return new PluginTrustDecision(true, manifest, null, true);
        }

        if (RequireSignature)
        {
            return new PluginTrustDecision(false, manifest, "signed plugin required", false);
        }
        return AllowUnsigned
            ? new PluginTrustDecision(true, manifest, null, false)
            : new PluginTrustDecision(false, manifest, "unsigned plugin rejected", false);
    }

    /// <summary>把一个具体 DLL 哈希加入 allowlist；调用方负责 Save。</summary>
    public void TrustPlugin(string pluginId, string dllSha256)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(dllSha256)) return;
        TrustedPlugins ??= [];
        TrustedPlugins.RemoveAll(item =>
            string.Equals(item.PluginId, pluginId, StringComparison.Ordinal)
            && string.Equals(item.DllSha256, dllSha256, StringComparison.OrdinalIgnoreCase));
        TrustedPlugins.Add(new TrustedPlugin { PluginId = pluginId, DllSha256 = dllSha256 });
    }

    public void Save() => Save(Path);

    public void Save(string? path = null)
    {
        TrustedPlugins ??= [];
        TrustedKeys ??= [];
        var target = string.IsNullOrWhiteSpace(path) ? Path : path;
        var directory = System.IO.Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temporary = target + ".tmp";
        File.WriteAllText(
            temporary,
            JsonSerializer.Serialize(this, PluginTrustJsonContext.Default.PluginTrustPolicy));
        File.Move(temporary, target, overwrite: true);
        Path = target;
    }

    public sealed class TrustedPlugin
    {
        public string PluginId { get; init; } = "";
        public string DllSha256 { get; init; } = "";
    }

    public sealed class TrustedKey
    {
        public string KeyId { get; init; } = "";
        public string PublicKeyPem { get; init; } = "";
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PluginTrustPolicy))]
public partial class PluginTrustJsonContext : JsonSerializerContext;
