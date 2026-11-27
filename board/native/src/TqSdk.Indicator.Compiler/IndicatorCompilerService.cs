using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FSharp.Compiler.CodeAnalysis;
using FSharp.Compiler.Diagnostics;
using Microsoft.FSharp.Control;
using TqSdk.Indicator.Contracts;

namespace TqSdk.Indicator.Compiler;

public sealed record IndicatorCompileDiagnostic(
    string Severity,
    string Code,
    string Message,
    string? File,
    int Line,
    int Column);

public sealed record IndicatorCompileResult(
    bool Success,
    bool Cached,
    string? DllPath,
    IReadOnlyList<IndicatorCompileDiagnostic> Diagnostics,
    string? Error);

/// <summary>
/// 使用 FSharp.Compiler.Service 把单文件 .fs/.fsx 指标源码编译为
/// 运行时可加载的 DLL。编译进程与 IndicatorHost 分离，避免加载编译器。
/// </summary>
public sealed class IndicatorCompilerService
{
    private static readonly string[] RequiredRuntimeReferences =
    [
        "System.Private.CoreLib.dll",
        "System.Runtime.dll",
        "System.Collections.dll",
        "System.Linq.dll",
        "System.Threading.dll",
        "System.Threading.Tasks.dll",
        "System.Runtime.Extensions.dll",
        "System.Console.dll",
        "netstandard.dll",
    ];

    private readonly FSharpChecker _checker = FSharpChecker.Create(
        null, null, null, null, null, null, null, null, null, null, null, null, null, null);

    public Task<IndicatorCompileResult> CompileAsync(
        string sourcePath,
        string outputDllPath,
        CancellationToken cancellationToken = default) =>
        CompileAsync([sourcePath], outputDllPath, cancellationToken);

    public async Task<IndicatorCompileResult> CompileAsync(
        IReadOnlyList<string> sourcePaths,
        string outputDllPath,
        CancellationToken cancellationToken = default)
    {
        outputDllPath = Path.GetFullPath(outputDllPath);
        if (sourcePaths.Count == 0)
        {
            return new IndicatorCompileResult(
                false,
                false,
                null,
                [],
                "at least one source file is required");
        }
        var normalizedSources = new List<string>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            var fullPath = Path.GetFullPath(sourcePath);
            if (!File.Exists(fullPath))
            {
                return new IndicatorCompileResult(
                    false,
                    false,
                    null,
                    [],
                    $"source not found: {fullPath}");
            }
            var extension = Path.GetExtension(fullPath);
            if (!string.Equals(extension, ".fs", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".fsx", StringComparison.OrdinalIgnoreCase))
            {
                return new IndicatorCompileResult(
                    false,
                    false,
                    null,
                    [],
                    "source must be .fs or .fsx");
            }
            normalizedSources.Add(fullPath);
        }
        var outputDirectory = Path.GetDirectoryName(outputDllPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }
        var temporaryOutput = Path.Combine(
            Path.GetDirectoryName(outputDllPath) ?? Path.GetTempPath(),
            $".{Path.GetFileNameWithoutExtension(outputDllPath)}.{Guid.NewGuid():N}.dll");
        var references = BuildReferences();
        var argv = new List<string>
        {
            "fsc.exe",
            "--target:library",
            "--noframework",
            "--targetprofile:netcore",
            "--simpleresolution",
            "--debug:portable",
            "-o:" + temporaryOutput,
        };
        argv.AddRange(references);
        argv.AddRange(normalizedSources);
        try
        {
            var compilation = _checker.Compile(argv.ToArray(), null);
            var result = await FSharpAsync
                .StartAsTask(compilation, null, cancellationToken)
                .ConfigureAwait(false);
            var diagnostics = result.Item1
                .Select(diagnostic => new IndicatorCompileDiagnostic(
                    diagnostic.Severity.ToString(),
                    diagnostic.ErrorNumber.ToString(),
                    diagnostic.Message,
                    string.IsNullOrWhiteSpace(diagnostic.FileName) ? null : diagnostic.FileName,
                    diagnostic.StartLine,
                    diagnostic.StartColumn))
                .ToArray();
            var failed = result.Item2 is not null
                         || diagnostics.Any(diagnostic =>
                             string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase));
            if (failed || !File.Exists(temporaryOutput))
            {
                TryDelete(temporaryOutput);
                return new IndicatorCompileResult(
                    false,
                    false,
                    null,
                    diagnostics,
                    result.Item2?.Value?.Message ?? "compilation failed");
            }
            File.Move(temporaryOutput, outputDllPath, overwrite: true);
            var pdb = Path.ChangeExtension(temporaryOutput, ".pdb");
            if (File.Exists(pdb))
            {
                File.Move(pdb, Path.ChangeExtension(outputDllPath, ".pdb"), overwrite: true);
            }
            return new IndicatorCompileResult(true, false, outputDllPath, diagnostics, null);
        }
        catch (Exception exception)
        {
            TryDelete(temporaryOutput);
            return new IndicatorCompileResult(false, false, null, [], exception.Message);
        }
    }

    /// <summary>
    /// 内容哈希缓存；相同源码、编译器、契约和引用集合只编译一次。
    /// </summary>
    public Task<IndicatorCompileResult> CompileCachedAsync(
        string sourcePath,
        string pluginId,
        string cacheDirectory,
        string installDirectory,
        CancellationToken cancellationToken = default) =>
        CompileCachedAsync(
            [sourcePath], pluginId, cacheDirectory, installDirectory, cancellationToken);

    public async Task<IndicatorCompileResult> CompileCachedAsync(
        IReadOnlyList<string> sourcePaths,
        string pluginId,
        string cacheDirectory,
        string installDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafePluginId(pluginId))
        {
            return new IndicatorCompileResult(
                false,
                false,
                null,
                [],
                "plugin id may contain only letters, digits, '.', '_' and '-'");
        }
        if (sourcePaths.Count == 0)
        {
            return new IndicatorCompileResult(false, false, null, [], "source not found");
        }
        var sources = new List<(string Name, byte[] Bytes)>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            if (!File.Exists(sourcePath))
            {
                return new IndicatorCompileResult(false, false, null, [], $"source not found: {sourcePath}");
            }
            sources.Add((
                Path.GetFileName(sourcePath),
                await File.ReadAllBytesAsync(sourcePath, cancellationToken)
                    .ConfigureAwait(false)));
        }
        var hash = ComputeCacheKey(sources);
        var sourceHash = ComputeSourceHash(sources);
        var cachePath = Path.Combine(cacheDirectory, hash);
        Directory.CreateDirectory(cachePath);
        var cachedDll = Path.Combine(cachePath, pluginId + ".dll");
        var targetDll = Path.Combine(installDirectory, pluginId + ".dll");
        if (File.Exists(cachedDll))
        {
            Install(cachedDll, targetDll);
            WriteManifest(targetDll, pluginId, sourceHash);
            return new IndicatorCompileResult(true, true, targetDll, [], null);
        }
        var compiled = await CompileAsync(sourcePaths, cachedDll, cancellationToken)
            .ConfigureAwait(false);
        if (!compiled.Success) return compiled;
        Install(cachedDll, targetDll);
        WriteManifest(targetDll, pluginId, sourceHash);
        return compiled with { DllPath = targetDll };
    }

    public string CacheKeyFor(string sourcePath)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        return ComputeCacheKey([(Path.GetFileName(sourcePath), bytes)]);
    }

    private static string ComputeCacheKey(IReadOnlyList<(string Name, byte[] Bytes)> sources)
    {
        using var sha = SHA256.Create();
        var header = Encoding.UTF8.GetBytes(
            $"{typeof(IndicatorCompilerService).Assembly.GetName().Version}\n"
            + $"{typeof(FSharpChecker).Assembly.GetName().Version}\n"
            + $"{typeof(IIndicatorPlugin).Assembly.GetName().Version}\n"
            + $"{typeof(Microsoft.FSharp.Core.FSharpOption<>).Assembly.GetName().Version}\n"
            + "net10.0\n");
        sha.TransformBlock(header, 0, header.Length, null, 0);
        foreach (var source in sources)
        {
            var name = Encoding.UTF8.GetBytes(source.Name + "\n");
            sha.TransformBlock(name, 0, name.Length, null, 0);
            sha.TransformBlock(source.Bytes, 0, source.Bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static string ComputeSourceHash(IReadOnlyList<(string Name, byte[] Bytes)> sources)
    {
        using var sha = SHA256.Create();
        foreach (var source in sources)
        {
            var name = Encoding.UTF8.GetBytes(source.Name + "\n");
            sha.TransformBlock(name, 0, name.Length, null, 0);
            sha.TransformBlock(source.Bytes, 0, source.Bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static void WriteManifest(string dllPath, string pluginId, string sourceHash)
    {
        var manifest = new IndicatorPluginManifest(
            IndicatorPluginManifest.CurrentSchemaVersion,
            pluginId,
            "1.0.0",
            IndicatorPluginManifest.Sha256Hex(dllPath),
            sourceHash);
        var path = IndicatorPluginManifest.PathForDll(dllPath);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, ManifestJsonOptions));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>用 PKCS#8 EC 私钥给已安装插件清单签名；公钥交给 host 信任策略。</summary>
    public static void SignManifest(string dllPath, string privateKeyPemPath, string keyId)
    {
        var manifestPath = IndicatorPluginManifest.PathForDll(dllPath);
        var manifest = JsonSerializer.Deserialize<IndicatorPluginManifest>(
                           File.ReadAllText(manifestPath),
                           ManifestJsonOptions)
                       ?? throw new InvalidDataException("empty plugin manifest");
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(privateKeyPemPath));
        var signature = key.SignData(
            IndicatorPluginManifest.SigningBytes(manifest),
            HashAlgorithmName.SHA256);
        var signed = manifest with
        {
            KeyId = keyId,
            Signature = Convert.ToBase64String(signature),
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(signed, ManifestJsonOptions));
    }

    private static void Install(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? ".");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.Copy(source, temporary, overwrite: true);
        File.Move(temporary, target, overwrite: true);
        var sourcePdb = Path.ChangeExtension(source, ".pdb");
        if (File.Exists(sourcePdb))
        {
            File.Copy(sourcePdb, Path.ChangeExtension(target, ".pdb"), overwrite: true);
        }
    }

    private static bool IsSafePluginId(string pluginId) =>
        pluginId.Length is > 0 and <= 100
        && pluginId.All(character =>
            char.IsAsciiLetterOrDigit(character)
            || character is '.' or '_' or '-');

    private static List<string> BuildReferences()
    {
        var references = new List<string>();
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
                                 ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var selected = new HashSet<string>(RequiredRuntimeReferences, StringComparer.OrdinalIgnoreCase);
        foreach (var path in trustedAssemblies)
        {
            if (selected.Contains(Path.GetFileName(path))
                && references.All(item => !string.Equals(item, "-r:" + path, StringComparison.Ordinal)))
            {
                references.Add("-r:" + path);
            }
        }
        references.Add("-r:" + typeof(IIndicatorPlugin).Assembly.Location);
        references.Add("-r:" + Path.Combine(AppContext.BaseDirectory, "FSharp.Core.dll"));
        return references;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best effort.
        }
    }
}
