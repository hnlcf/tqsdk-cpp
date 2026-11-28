using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FSharp.Compiler.CodeAnalysis;
using FSharp.Compiler.Diagnostics;
using Microsoft.FSharp.Control;
using TqSdk.Indicator.Contracts;
using TqSdk.Strategy.Contracts;
using TqSdk.Host.Contracts;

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
    string? Error,
    string? PluginId = null);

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
    /// 安装文件名和清单 id 始终取插件 <c>Descriptor.Id</c>；
    /// <paramref name="pluginId"/> 只是文件名提示，用于清理旧版本按文件名
    /// 写错 id 的残留安装。
    /// </summary>
    public Task<IndicatorCompileResult> CompileCachedAsync(
        string sourcePath,
        string? pluginId,
        string cacheDirectory,
        string installDirectory,
        CancellationToken cancellationToken = default) =>
        CompileCachedAsync(
            [sourcePath], pluginId, cacheDirectory, installDirectory, cancellationToken);

    public async Task<IndicatorCompileResult> CompileCachedAsync(
        IReadOnlyList<string> sourcePaths,
        string? pluginId,
        string cacheDirectory,
        string installDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(pluginId) && !IsSafePluginId(pluginId))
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
        var cachedDll = Path.Combine(cachePath, "plugin.dll");
        IReadOnlyList<IndicatorCompileDiagnostic> diagnostics = [];
        var cached = File.Exists(cachedDll);
        if (!cached)
        {
            var compiled = await CompileAsync(sourcePaths, cachedDll, cancellationToken)
                .ConfigureAwait(false);
            if (!compiled.Success) return compiled;
            diagnostics = compiled.Diagnostics;
        }
        var inspection = InspectPluginId(cachedDll);
        if (inspection.Id is null)
        {
            return new IndicatorCompileResult(false, cached, null, diagnostics, inspection.Error);
        }
        var declaredId = inspection.Id;
        var targetDll = Path.Combine(installDirectory, declaredId + ".dll");
        Install(cachedDll, targetDll);
        WriteManifest(targetDll, declaredId, sourceHash, inspection.Version ?? "1.0.0");
        RemoveStaleInstall(installDirectory, pluginId, declaredId);
        CleanupLegacyCacheFiles(cachePath);
        return new IndicatorCompileResult(
            true, cached, targetDll, diagnostics, null, declaredId);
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

    private static void WriteManifest(
        string dllPath,
        string pluginId,
        string? sourceHash,
        string version)
    {
        var manifest = new IndicatorPluginManifest(
            IndicatorPluginManifest.CurrentSchemaVersion,
            pluginId,
            version,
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

    private readonly record struct PluginIdentity(string? Id, string? Version, string? Error);

    /// <summary>
    /// 在隔离的 collectible 上下文里实例化编译产物，读取插件自己声明的 id/版本。
    /// 清单 id 必须与 Descriptor.Id 一致，否则 host 会拒绝加载；旧版本把
    /// 源文件名直接写进清单，导致 <c>MultiEma.fs</c> 这类模板安装后不可见。
    /// </summary>
    private static PluginIdentity InspectPluginId(string dllPath)
    {
        var context = new AssemblyLoadContext(
            "indicator-inspect-" + Guid.NewGuid().ToString("N"),
            isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
            var plugins = new List<(Type Type, IIndicatorPlugin Plugin)>();
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsAbstract
                    || !typeof(IIndicatorPlugin).IsAssignableFrom(type)
                    || type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }
                if (Activator.CreateInstance(type) is IIndicatorPlugin plugin)
                {
                    plugins.Add((type, plugin));
                }
            }
            if (plugins.Count == 0)
            {
                return new(null, null,
                    "no public IIndicatorPlugin type with a parameterless constructor");
            }
            if (plugins.Count > 1)
            {
                var names = string.Join(", ", plugins.Select(item => item.Type.FullName));
                return new(null, null,
                    "a plugin DLL must declare exactly one indicator; rename the extra types: "
                    + names);
            }
            var descriptor = plugins[0].Plugin.Descriptor;
            var id = descriptor.Id;
            if (string.IsNullOrWhiteSpace(id) || !IsSafePluginId(id))
            {
                return new(null, null,
                    $"invalid plugin id '{id}' (letters, digits, '.', '_' and '-' only)");
            }
            var version = string.IsNullOrWhiteSpace(descriptor.Version)
                ? null
                : descriptor.Version;
            return new(id, version, null);
        }
        catch (ReflectionTypeLoadException exception)
        {
            var message = string.Join(
                "; ",
                exception.LoaderExceptions
                    .Where(item => item is not null)
                    .Select(item => item!.Message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(4));
            return new(null, null, "cannot load compiled plugin: "
                                   + (message.Length > 0 ? message : exception.Message));
        }
        catch (Exception exception)
        {
            return new(null, null, "cannot load compiled plugin: " + exception.Message);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// 安装预编译插件 DLL（C#/F# 等）：读取 Descriptor.Id，复制为
    /// <c>&lt;id&gt;.dll</c>，按 DLL 哈希和 descriptor 版本写清单，可选签名。
    /// </summary>
    public IndicatorCompileResult InstallDll(
        string dllPath,
        string installDirectory,
        string? signingKeyPath = null,
        string? signingKeyId = null)
    {
        var fullPath = Path.GetFullPath(dllPath);
        if (!File.Exists(fullPath))
        {
            return new(false, false, null, [], $"plugin dll not found: {fullPath}");
        }
        if (!string.Equals(
                Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, false, null, [], "precompiled plugin must be a .dll");
        }
        var identity = InspectPluginId(fullPath);
        if (identity.Id is null)
        {
            return new(false, false, null, [], identity.Error);
        }
        Directory.CreateDirectory(installDirectory);
        var targetDll = Path.Combine(installDirectory, identity.Id + ".dll");
        if (!string.Equals(
                fullPath, Path.GetFullPath(targetDll), StringComparison.Ordinal))
        {
            Install(fullPath, targetDll);
        }
        WriteManifest(targetDll, identity.Id, sourceHash: null, identity.Version ?? "1.0.0");
        RemoveStaleInstall(installDirectory, Path.GetFileNameWithoutExtension(fullPath), identity.Id);
        if (!string.IsNullOrWhiteSpace(signingKeyPath))
        {
            try
            {
                SignManifest(
                    targetDll,
                    signingKeyPath,
                    string.IsNullOrWhiteSpace(signingKeyId) ? "local" : signingKeyId);
            }
            catch (Exception exception)
            {
                return new(
                    false, false, targetDll, [], "signing failed: " + exception.Message,
                    identity.Id);
            }
        }
        return new IndicatorCompileResult(true, false, targetDll, [], null, identity.Id);
    }

    /// <summary>安装预编译策略 DLL：读取 StrategyDescriptor.Id 并生成清单。</summary>
    public IndicatorCompileResult InstallStrategyDll(
        string dllPath,
        string installDirectory,
        string? signingKeyPath = null,
        string? signingKeyId = null)
    {
        var fullPath = Path.GetFullPath(dllPath);
        if (!File.Exists(fullPath))
        {
            return new(false, false, null, [], $"strategy dll not found: {fullPath}");
        }
        if (!string.Equals(
                Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, false, null, [], "precompiled strategy must be a .dll");
        }
        var identity = InspectStrategyPluginId(fullPath);
        if (identity.Id is null)
        {
            return new(false, false, null, [], identity.Error);
        }
        Directory.CreateDirectory(installDirectory);
        var targetDll = Path.Combine(installDirectory, identity.Id + ".dll");
        if (!string.Equals(
                fullPath, Path.GetFullPath(targetDll), StringComparison.Ordinal))
        {
            Install(fullPath, targetDll);
        }
        WriteManifest(targetDll, identity.Id, sourceHash: null, identity.Version ?? "1.0.0");
        if (!string.IsNullOrWhiteSpace(signingKeyPath))
        {
            try
            {
                SignManifest(
                    targetDll,
                    signingKeyPath,
                    string.IsNullOrWhiteSpace(signingKeyId) ? "local" : signingKeyId);
            }
            catch (Exception exception)
            {
                return new(
                    false, false, targetDll, [], "signing failed: " + exception.Message,
                    identity.Id);
            }
        }
        return new IndicatorCompileResult(true, false, targetDll, [], null, identity.Id);
    }

    private static PluginIdentity InspectStrategyPluginId(string dllPath)
    {
        var context = new AssemblyLoadContext(
            "strategy-inspect-" + Guid.NewGuid().ToString("N"),
            isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
            var plugins = new List<(Type Type, IStrategyPlugin Plugin)>();
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsAbstract
                    || !typeof(IStrategyPlugin).IsAssignableFrom(type)
                    || type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }
                if (Activator.CreateInstance(type) is IStrategyPlugin plugin)
                {
                    plugins.Add((type, plugin));
                }
            }
            if (plugins.Count == 0)
            {
                return new(null, null,
                    "no public IStrategyPlugin type with a parameterless constructor");
            }
            if (plugins.Count > 1)
            {
                var names = string.Join(", ", plugins.Select(item => item.Type.FullName));
                return new(null, null,
                    "a strategy DLL must declare exactly one strategy: " + names);
            }
            var descriptor = plugins[0].Plugin.Descriptor;
            if (string.IsNullOrWhiteSpace(descriptor.Id) || !IsSafePluginId(descriptor.Id))
            {
                return new(null, null,
                    $"invalid strategy id '{descriptor.Id}' (letters, digits, '.', '_' and '-' only)");
            }
            return new(
                descriptor.Id,
                string.IsNullOrWhiteSpace(descriptor.Version) ? null : descriptor.Version,
                null);
        }
        catch (ReflectionTypeLoadException exception)
        {
            var message = string.Join(
                "; ",
                exception.LoaderExceptions
                    .Where(item => item is not null)
                    .Select(item => item!.Message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(4));
            return new(null, null, "cannot load compiled strategy: "
                                   + (message.Length > 0 ? message : exception.Message));
        }
        catch (Exception exception)
        {
            return new(null, null, "cannot load compiled strategy: " + exception.Message);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// 旧版本按文件名安装插件；当提示 id 与插件真实 id 不同，且该位置的
    /// DLL 实际声明的是同一个插件时，删除这份不可加载的残留。
    /// </summary>
    private static void RemoveStaleInstall(
        string installDirectory,
        string? requestedId,
        string declaredId)
    {
        if (string.IsNullOrWhiteSpace(requestedId)
            || string.Equals(requestedId, declaredId, StringComparison.Ordinal))
        {
            return;
        }
        var staleDll = Path.Combine(installDirectory, requestedId + ".dll");
        if (!File.Exists(staleDll)) return;
        if (!string.Equals(InspectPluginId(staleDll).Id, declaredId, StringComparison.Ordinal))
        {
            return;
        }
        // Windows 会锁住内存映射中的 DLL；卸载 collectible 上下文后强制回收，
        // 再删除才能稳定生效。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        DeleteWithRetry(staleDll);
        DeleteWithRetry(IndicatorPluginManifest.PathForDll(staleDll));
        DeleteWithRetry(Path.ChangeExtension(staleDll, ".pdb"));
    }

    private static void CleanupLegacyCacheFiles(string cachePath)
    {
        foreach (var pattern in new[] { "*.dll", "*.pdb" })
        {
            foreach (var path in Directory.EnumerateFiles(cachePath, pattern))
            {
                if (string.Equals(
                        Path.GetFileName(path),
                        "plugin" + Path.GetExtension(path),
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                TryDelete(path);
            }
        }
    }

    private static void DeleteWithRetry(string path)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (Exception exception) when (
                (exception is IOException or UnauthorizedAccessException) && attempt < 11)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
            catch
            {
                return;
            }
        }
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

    public static bool IsSafePluginId(string pluginId) =>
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
