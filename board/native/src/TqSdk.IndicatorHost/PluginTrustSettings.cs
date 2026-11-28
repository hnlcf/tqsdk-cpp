using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost;

internal sealed record PluginTrustDecision(
    bool Allowed,
    IndicatorPluginManifest? Manifest,
    string? Error,
    bool HasSignature);

/// <summary>
/// 用户插件信任策略。默认允许本地未签名插件以保持开发兼容；
/// 可通过 TQSDK_PLUGIN_TRUST 指向严格策略文件，要求清单、哈希或 ECDSA 签名。
/// 这不是操作系统沙箱，插件仍以当前用户权限运行。
/// </summary>
internal sealed class PluginTrustSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public int SchemaVersion { get; init; } = 1;
    public bool AllowUnsigned { get; init; } = true;
    public bool RequireManifest { get; init; }
    public bool RequireSignature { get; init; }
    public List<TrustedPlugin> TrustedPlugins { get; init; } = [];
    public List<TrustedKey> TrustedKeys { get; init; } = [];

    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("TQSDK_PLUGIN_TRUST")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugin-trust.json");

    public static PluginTrustSettings Load(string? path = null)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
            if (!File.Exists(target)) return new PluginTrustSettings();
            return JsonSerializer.Deserialize<PluginTrustSettings>(
                       File.ReadAllText(target),
                       JsonOptions)
                   ?? new PluginTrustSettings();
        }
        catch
        {
            // A corrupt trust file fails closed for signed requirements, but
            // keeps the default local-unsigned policy to avoid bricking the UI.
            return new PluginTrustSettings();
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
            manifest = JsonSerializer.Deserialize<IndicatorPluginManifest>(
                           File.ReadAllText(manifestPath),
                           JsonOptions)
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
        if (TrustedPlugins.Any(item =>
                string.Equals(item.PluginId, manifest.PluginId, StringComparison.Ordinal)
                && string.Equals(item.DllSha256, actualHash, StringComparison.OrdinalIgnoreCase)))
        {
            return new PluginTrustDecision(true, manifest, null,
                !string.IsNullOrWhiteSpace(manifest.Signature));
        }

        var hasSignature = !string.IsNullOrWhiteSpace(manifest.Signature);
        if (hasSignature)
        {
            var key = TrustedKeys.FirstOrDefault(item =>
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
                var valid = ecdsa.VerifyData(
                    IndicatorPluginManifest.SigningBytes(manifest),
                    signature,
                    HashAlgorithmName.SHA256);
                if (!valid)
                {
                    return new PluginTrustDecision(
                        false, manifest, "plugin signature invalid", true);
                }
            }
            catch (Exception exception)
            {
                return new PluginTrustDecision(
                    false, manifest, "plugin signature verification failed: " + exception.Message, true);
            }
            return new PluginTrustDecision(true, manifest, null, true);
        }

        if (RequireSignature)
        {
            return new PluginTrustDecision(
                false, manifest, "signed plugin required", false);
        }
        return AllowUnsigned
            ? new PluginTrustDecision(true, manifest, null, false)
            : new PluginTrustDecision(false, manifest, "unsigned plugin rejected", false);
    }

    internal sealed class TrustedPlugin
    {
        public string PluginId { get; init; } = "";
        public string DllSha256 { get; init; } = "";
    }

    internal sealed class TrustedKey
    {
        public string KeyId { get; init; } = "";
        public string PublicKeyPem { get; init; } = "";
    }
}
