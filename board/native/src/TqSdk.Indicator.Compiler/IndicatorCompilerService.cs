using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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

    public async Task<IndicatorCompileResult> CompileAsync(
        string sourcePath,
        string outputDllPath,
        CancellationToken cancellationToken = default)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        outputDllPath = Path.GetFullPath(outputDllPath);
        if (!File.Exists(sourcePath))
        {
            return new IndicatorCompileResult(
                false,
                false,
                null,
                [],
                $"source not found: {sourcePath}");
        }
        var extension = Path.GetExtension(sourcePath);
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
        argv.Add(sourcePath);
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
    public async Task<IndicatorCompileResult> CompileCachedAsync(
        string sourcePath,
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
        if (!File.Exists(sourcePath))
        {
            return new IndicatorCompileResult(false, false, null, [], "source not found");
        }
        var bytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken)
            .ConfigureAwait(false);
        var hash = ComputeCacheKey(bytes);
        var cachePath = Path.Combine(cacheDirectory, hash);
        Directory.CreateDirectory(cachePath);
        var cachedDll = Path.Combine(cachePath, pluginId + ".dll");
        var targetDll = Path.Combine(installDirectory, pluginId + ".dll");
        if (File.Exists(cachedDll))
        {
            Install(cachedDll, targetDll);
            return new IndicatorCompileResult(true, true, targetDll, [], null);
        }
        var compiled = await CompileAsync(sourcePath, cachedDll, cancellationToken)
            .ConfigureAwait(false);
        if (!compiled.Success) return compiled;
        Install(cachedDll, targetDll);
        return compiled with { DllPath = targetDll };
    }

    public string CacheKeyFor(string sourcePath)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        return ComputeCacheKey(bytes);
    }

    private static string ComputeCacheKey(byte[] source)
    {
        using var sha = SHA256.Create();
        var header = Encoding.UTF8.GetBytes(
            $"{typeof(IndicatorCompilerService).Assembly.GetName().Version}\n"
            + $"{typeof(FSharpChecker).Assembly.GetName().Version}\n"
            + $"{typeof(IIndicatorPlugin).Assembly.GetName().Version}\n"
            + $"{typeof(Microsoft.FSharp.Core.FSharpOption<>).Assembly.GetName().Version}\n"
            + "net10.0\n");
        sha.TransformBlock(header, 0, header.Length, null, 0);
        sha.TransformFinalBlock(source, 0, source.Length);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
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
