using System.Diagnostics;
using System.Text.Json;
using TqSdk.Indicator.Contracts;

namespace TqSdk.IndicatorHost.Client;

public sealed class IndicatorCompilerOptions
{
    public string? CompilerPath { get; init; }
    public string? CacheDirectory { get; init; }
    public string? PluginDirectory { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(90);
    public string? SigningKeyPath { get; init; }
    public string? SigningKeyId { get; init; }
}

/// <summary>
/// 启动独立的 FSharp.Compiler.Service 编译进程；客户端本身不加载 FCS。
/// </summary>
public sealed class IndicatorCompilerProcess
{
    public static Task<IndicatorCompileResultDto> CompileAndInstallAsync(
        string sourcePath,
        string? pluginId = null,
        IndicatorCompilerOptions? options = null,
        CancellationToken cancellationToken = default) =>
        CompileAndInstallAsync(
            [sourcePath], pluginId, options, cancellationToken);

    public static async Task<IndicatorCompileResultDto> CompileAndInstallAsync(
        IReadOnlyList<string> sourcePaths,
        string? pluginId = null,
        IndicatorCompilerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new IndicatorCompilerOptions();
        var compilerPath = ResolveCompilerPath(options.CompilerPath);
        if (compilerPath is null)
        {
            return Failed("F# 编译器不存在；设置 TQSDK_INDICATOR_COMPILER");
        }
        if (sourcePaths.Count == 0)
        {
            return Failed("至少需要一个源码文件");
        }
        foreach (var sourcePath in sourcePaths)
        {
            if (!File.Exists(sourcePath))
            {
                return Failed($"源码文件不存在: {sourcePath}");
            }
        }
        var cacheDirectory = options.CacheDirectory
                             ?? Path.Combine(
                                 Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                 "tqsdk",
                                 "cache",
                                 "indicator-compile");
        var pluginDirectory = options.PluginDirectory
                             ?? Environment.GetEnvironmentVariable("TQSDK_INDICATOR_PLUGINS")
                             ?? Path.Combine(
                                 Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                 "tqsdk",
                                 "plugins",
                                 "indicators");
        var isDll = string.Equals(
            Path.GetExtension(compilerPath),
            ".dll",
            StringComparison.OrdinalIgnoreCase);
        var startInfo = new ProcessStartInfo
        {
            FileName = isDll ? "dotnet" : compilerPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(compilerPath) ?? AppContext.BaseDirectory,
        };
        if (isDll) startInfo.ArgumentList.Add(compilerPath);
        foreach (var sourcePath in sourcePaths)
        {
            startInfo.ArgumentList.Add("--source");
            startInfo.ArgumentList.Add(Path.GetFullPath(sourcePath));
        }
        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            startInfo.ArgumentList.Add("--id");
            startInfo.ArgumentList.Add(pluginId);
        }
        startInfo.ArgumentList.Add("--output-dir");
        startInfo.ArgumentList.Add(pluginDirectory);
        startInfo.ArgumentList.Add("--cache-dir");
        startInfo.ArgumentList.Add(cacheDirectory);
        if (!string.IsNullOrWhiteSpace(options.SigningKeyPath))
        {
            startInfo.ArgumentList.Add("--sign-key");
            startInfo.ArgumentList.Add(options.SigningKeyPath);
            startInfo.ArgumentList.Add("--key-id");
            startInfo.ArgumentList.Add(options.SigningKeyId ?? "local");
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) return Failed("无法启动 F# 编译器");
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken)
                .WaitAsync(options.Timeout, cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (stdout.Length > 0)
            {
                try
                {
                    var result = JsonSerializer.Deserialize(
                        stdout,
                        IndicatorJsonContext.Default.IndicatorCompileResultDto);
                    if (result is not null) return result;
                }
                catch (JsonException)
                {
                    // Fall through with raw compiler output.
                }
            }
            return Failed(
                process.ExitCode == 0
                    ? "编译器没有返回结果"
                    : $"编译失败 (exit {process.ExitCode}): {Trim(stderr + stdout)}");
        }
        catch (TimeoutException)
        {
            TryKill(process);
            return Failed("编译超时");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception exception)
        {
            TryKill(process);
            return Failed(exception.Message);
        }
    }

    private static string? ResolveCompilerPath(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return Existing(requested);
        }
        var environment = Environment.GetEnvironmentVariable("TQSDK_INDICATOR_COMPILER");
        if (!string.IsNullOrWhiteSpace(environment))
        {
            return Existing(environment);
        }
        var executable = OperatingSystem.IsWindows()
            ? "TqSdk.Indicator.Compiler.exe"
            : "TqSdk.Indicator.Compiler";
        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDirectory, executable),
                     Path.Combine(baseDirectory, "compiler", executable),
                     Path.Combine(baseDirectory, "host", "compiler", executable),
                 })
        {
            if (IsExecutable(candidate)) return candidate;
        }
        var current = new DirectoryInfo(baseDirectory);
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.Parent)
        {
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                var candidate = Path.Combine(
                    current.FullName,
                    "src",
                    "TqSdk.Indicator.Compiler",
                    "bin",
                    configuration,
                    "net10.0",
                    executable);
                if (IsExecutable(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool IsExecutable(string path)
    {
        if (!File.Exists(path)) return false;
        var fileName = Path.GetFileName(path);
        var dllName = string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(path) + ".dll"
            : fileName + ".dll";
        return File.Exists(Path.Combine(Path.GetDirectoryName(path) ?? ".", dllName));
    }

    private static string? Existing(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full)) return full;
        var dll = full + ".dll";
        return File.Exists(dll) ? dll : null;
    }

    private static IndicatorCompileResultDto Failed(string error) =>
        new(false, false, null, [], error);

    private static string Trim(string value) =>
        value.Length <= 2000 ? value : value[..2000];

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort.
        }
    }
}
