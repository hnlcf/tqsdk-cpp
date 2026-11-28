using System.Diagnostics;
using System.Text.Json;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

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
/// 启动独立的 FSharp.Compiler.Service 编译/安装进程；客户端本身不加载 FCS。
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
        var arguments = new List<string>();
        foreach (var sourcePath in sourcePaths)
        {
            arguments.Add("--source");
            arguments.Add(Path.GetFullPath(sourcePath));
        }
        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            arguments.Add("--id");
            arguments.Add(pluginId);
        }
        arguments.Add("--output-dir");
        arguments.Add(ResolvePluginDirectory(options));
        arguments.Add("--cache-dir");
        arguments.Add(
            options.CacheDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "cache",
                "indicator-compile"));
        AppendSigningArguments(arguments, options);
        return await RunCompilerAsync(arguments, "编译", options, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 安装预编译插件 DLL（C#/F# 等）：由安装工具读取 Descriptor.Id、
    /// 复制为 &lt;id&gt;.dll 并生成清单。
    /// </summary>
    public static async Task<IndicatorCompileResultDto> InstallDllAsync(
        string dllPath,
        IndicatorCompilerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new IndicatorCompilerOptions();
        if (!File.Exists(dllPath))
        {
            return Failed($"插件 DLL 不存在: {dllPath}");
        }
        if (!string.Equals(
                Path.GetExtension(dllPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            return Failed("预编译插件必须是 .dll");
        }
        var arguments = new List<string>
        {
            "--dll",
            Path.GetFullPath(dllPath),
            "--output-dir",
            ResolvePluginDirectory(options),
        };
        AppendSigningArguments(arguments, options);
        return await RunCompilerAsync(arguments, "安装", options, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>为预编译策略 DLL 生成/更新清单（--strategy-dll 模式）。</summary>
    public static async Task<IndicatorCompileResultDto> InstallStrategyDllAsync(
        string dllPath,
        string? outputDirectory = null,
        IndicatorCompilerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new IndicatorCompilerOptions();
        if (!File.Exists(dllPath))
        {
            return Failed($"策略 DLL 不存在: {dllPath}");
        }
        if (!string.Equals(
                Path.GetExtension(dllPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            return Failed("预编译策略必须是 .dll");
        }
        var arguments = new List<string>
        {
            "--strategy-dll",
            Path.GetFullPath(dllPath),
            "--output-dir",
            ResolveStrategyPluginDirectory(outputDirectory),
        };
        AppendSigningArguments(arguments, options);
        return await RunCompilerAsync(arguments, "安装策略", options, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string ResolveStrategyPluginDirectory(string? outputDirectory) =>
        outputDirectory
        ?? Environment.GetEnvironmentVariable("TQSDK_STRATEGY_PLUGINS")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugins",
            "strategies");

    private static string ResolvePluginDirectory(IndicatorCompilerOptions options) =>
        options.PluginDirectory
        ?? Environment.GetEnvironmentVariable("TQSDK_INDICATOR_PLUGINS")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugins",
            "indicators");

    private static void AppendSigningArguments(
        List<string> arguments,
        IndicatorCompilerOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SigningKeyPath)) return;
        arguments.Add("--sign-key");
        arguments.Add(options.SigningKeyPath);
        arguments.Add("--key-id");
        arguments.Add(options.SigningKeyId ?? "local");
    }

    private static async Task<IndicatorCompileResultDto> RunCompilerAsync(
        IReadOnlyList<string> arguments,
        string action,
        IndicatorCompilerOptions options,
        CancellationToken cancellationToken)
    {
        var compilerPath = ResolveCompilerPath(options.CompilerPath);
        if (compilerPath is null)
        {
            return Failed("指标安装工具不存在；设置 TQSDK_INDICATOR_COMPILER");
        }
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
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) return Failed($"无法启动指标{action}工具");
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
                    ? "指标工具没有返回结果"
                    : $"{action}失败 (exit {process.ExitCode}): {Trim(stderr + stdout)}");
        }
        catch (TimeoutException)
        {
            TryKill(process);
            return Failed($"{action}超时");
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
