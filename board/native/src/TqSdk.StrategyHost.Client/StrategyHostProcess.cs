using System.Diagnostics;
using System.Text;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.StrategyHost.Client;

public sealed class StrategyHostProcessOptions
{
    public string? HostPath { get; init; }
    public string? UserStrategyDirectory { get; init; }
    public TipEndpoint? Endpoint { get; init; }
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>启动独立 StrategyHost；策略进程不能访问交易客户端。</summary>
public sealed class StrategyHostProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly TipEndpoint _endpoint;
    private readonly TaskCompletionSource _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _logGate = new();
    private readonly List<string> _logs = [];
    private bool _disposed;

    private StrategyHostProcess(Process process, TipEndpoint endpoint)
    {
        _process = process;
        _endpoint = endpoint;
    }

    public StrategyHostClient? Client { get; private set; }
    public int ProcessId => _process.Id;
    public TipEndpoint Endpoint => _endpoint;

    public IReadOnlyList<string> Logs
    {
        get
        {
            lock (_logGate) return _logs.ToArray();
        }
    }

    public static async Task<StrategyHostProcess> StartAsync(
        StrategyHostProcessOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new StrategyHostProcessOptions();
        var hostPath = ResolveHostPath(options.HostPath)
                       ?? throw new FileNotFoundException(
                           "TqSdk.StrategyHost not found; set TQSDK_STRATEGY_HOST (base="
                           + AppContext.BaseDirectory + ")");
        var endpoint = options.Endpoint ?? TipEndpoint.CreateDefault("tqsdk-strategy-host");
        if (endpoint.Kind == TipTransportKind.UnixDomainSocket && endpoint.Address.Length > 100)
        {
            throw new ArgumentException("strategy host socket path is too long", nameof(options));
        }
        var token = Guid.NewGuid().ToString("N");
        var startInfo = BuildStartInfo(
            hostPath, endpoint, token, options.UserStrategyDirectory);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var instance = new StrategyHostProcess(process, endpoint);
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is null) return;
            if (args.Data.StartsWith("READY ", StringComparison.Ordinal))
            {
                instance._ready.TrySetResult();
            }
            else
            {
                instance.Log(args.Data);
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null) instance.Log(args.Data);
        };
        process.Exited += (_, _) =>
        {
            if (!instance._ready.Task.IsCompleted)
            {
                instance._ready.TrySetException(new InvalidOperationException(
                    $"strategy host exited before ready (code {SafeExitCode(process)})"));
            }
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("failed to start strategy host");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await instance._ready.Task
                .WaitAsync(options.StartupTimeout, cancellationToken)
                .ConfigureAwait(false);
            instance.Client = await StrategyHostClient.ConnectAsync(
                    endpoint, token, cancellationToken)
                .ConfigureAwait(false);
            return instance;
        }
        catch (Exception exception)
        {
            var logs = string.Join(" | ", instance.Logs.TakeLast(8));
            await instance.StopProcessAsync().ConfigureAwait(false);
            process.Dispose();
            throw new InvalidOperationException(
                $"failed to start strategy host ({hostPath}): {exception.Message}; logs: {logs}",
                exception);
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _process.WaitForExitAsync(cancellationToken);

    private static ProcessStartInfo BuildStartInfo(
        string hostPath,
        TipEndpoint endpoint,
        string token,
        string? userStrategyDirectory)
    {
        var isDll = string.Equals(
            Path.GetExtension(hostPath), ".dll", StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo
        {
            FileName = isDll ? "dotnet" : hostPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(hostPath) ?? AppContext.BaseDirectory,
        };
        if (isDll) info.ArgumentList.Add(hostPath);
        info.ArgumentList.Add("--transport");
        info.ArgumentList.Add(endpoint.TransportName);
        info.ArgumentList.Add("--endpoint");
        info.ArgumentList.Add(endpoint.Address);
        info.ArgumentList.Add("--token");
        info.ArgumentList.Add(token);
        if (!string.IsNullOrWhiteSpace(userStrategyDirectory))
        {
            info.ArgumentList.Add("--plugins");
            info.ArgumentList.Add(userStrategyDirectory);
        }
        return info;
    }

    private static string? ResolveHostPath(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return Existing(requested);
        var environment = Environment.GetEnvironmentVariable("TQSDK_STRATEGY_HOST");
        if (!string.IsNullOrWhiteSpace(environment))
        {
            var fromEnvironment = Existing(environment);
            if (fromEnvironment is not null) return fromEnvironment;
        }
        var executable = OperatingSystem.IsWindows()
            ? "TqSdk.StrategyHost.exe"
            : "TqSdk.StrategyHost";
        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDirectory, executable),
                     Path.Combine(baseDirectory, "host", executable),
                     // 兼容旧布局：0.5.0-rc.1 之前 StrategyHost 在 host/strategy。
                     Path.Combine(baseDirectory, "host", "strategy", executable),
                 })
        {
            if (IsHostExecutable(candidate)) return candidate;
        }
        var current = new DirectoryInfo(baseDirectory);
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.Parent)
        {
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                var apphost = Path.Combine(
                    current.FullName,
                    "src",
                    "TqSdk.StrategyHost",
                    "bin",
                    configuration,
                    "net10.0",
                    executable);
                if (IsHostExecutable(apphost)) return apphost;
            }
        }
        return null;
    }

    private static bool IsHostExecutable(string path)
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

    private void Log(string line)
    {
        lock (_logGate)
        {
            _logs.Add(line);
            if (_logs.Count > 200) _logs.RemoveAt(0);
        }
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }

    private async Task StopProcessAsync()
    {
        try
        {
            if (Client is not null) await Client.ShutdownAsync().ConfigureAwait(false);
            if (!_process.HasExited)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (Client is not null) await Client.DisposeAsync().ConfigureAwait(false);
        await StopProcessAsync().ConfigureAwait(false);
        _process.Dispose();
    }
}
