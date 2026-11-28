using System.Security.Cryptography;
using System.Text;
using TqSdk.Indicator.Contracts;

namespace TqSdk.Host.Contracts;

/// <summary>
/// 指标插件的完整性清单。compiler 在安装 DLL 时写入同目录
/// <c>&lt;dll&gt;.manifest.json</c>；host 加载前校验 DLL 哈希。
/// 可选的 ECDSA P-256 签名用于来源信任，而不是在进程内做安全沙箱。
/// </summary>
public sealed record IndicatorPluginManifest(
    int SchemaVersion,
    string PluginId,
    string Version,
    string DllSha256,
    string? SourceSha256 = null,
    string? KeyId = null,
    string? Signature = null)
{
    public const int CurrentSchemaVersion = 1;

    public static string PathForDll(string dllPath) => dllPath + ".manifest.json";

    /// <summary>签名覆盖的稳定文本；不包含 Signature 字段本身。</summary>
    public string SigningPayload() =>
        string.Join(
            '\n',
            $"schema={SchemaVersion}",
            $"plugin={PluginId}",
            $"version={Version}",
            $"dll={DllSha256}",
            $"source={SourceSha256 ?? ""}");

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Hex(string path) =>
        Sha256Hex(File.ReadAllBytes(path));

    public static byte[] SigningBytes(IndicatorPluginManifest manifest) =>
        Encoding.UTF8.GetBytes(manifest.SigningPayload());
}
