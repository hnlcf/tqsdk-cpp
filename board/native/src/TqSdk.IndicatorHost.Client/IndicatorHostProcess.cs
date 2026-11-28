using System.Diagnostics;
using System.Text;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost.Client;

public sealed class IndicatorHostProcessOptions
{
    public string? HostPath { get; init; }
    public string? UserPluginDirectory { get; init; }
    public string? TrustPath { get; init; }
    public TipEndpoint? Endpoint { get; init; }
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// 启动/停止独立指标 host。host 与 Desktop 之间只通过 TIP1 通信；
/// 进程崩溃不会影响 Avalonia 客户端。
/// </summary>
public sealed class IndicatorHostProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly TipEndpoint _endpoint;
    private readonly TaskCompletionSource _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _logGate = new();
    private readonly List<string> _logs = [];
    private bool _disposed;

    private IndicatorHostProcess(Process process, TipEndpoint endpoint)
    {
        _process = process;
        _endpoint = endpoint;
    }

    public IndicatorHostClient? Client { get; private set; }
    public int ProcessId => _process.Id;
    public TipEndpoint Endpoint => _endpoint;
    public IReadOnlyList<string> Logs
    {
        get
        {
            lock (_logGate) return _logs.ToArray();
        }
    }

    public event EventHandler<string>? LogLine;

    public static async Task<IndicatorHostProcess> StartAsync(
        IndicatorHostProcessOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new IndicatorHostProcessOptions();
        var hostPath = ResolveHostPath(options.HostPath)
                       ?? throw new FileNotFoundException(
                           "TqSdk.IndicatorHost not found; set TQSDK_INDICATOR_HOST (base=" + AppContext.BaseDirectory + ")");
        var endpoint = options.Endpoint ?? TipEndpoint.CreateDefault();
        if (endpoint.Kind == TipTransportKind.UnixDomainSocket && endpoint.Address.Length > 100)
        {
            throw new ArgumentException("indicator host socket path is too long", nameof(options));
        }
        var token = Guid.NewGuid().ToString("N");
        var startInfo = BuildStartInfo(
            hostPath,
            endpoint,
            token,
            options.UserPluginDirectory,
            options.TrustPath);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var instance = new IndicatorHostProcess(process, endpoint);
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
                    $"indicator host exited before ready (code {SafeExitCode(process)})"));
            }
        };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("failed to start indicator host");
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await instance._ready.Task
                .WaitAsync(options.StartupTimeout, cancellationToken)
                .ConfigureAwait(false);
            instance.Client = await IndicatorHostClient.ConnectAsync(
                    endpoint,
                    token,
                    cancellationToken)
                .ConfigureAwait(false);
            return instance;
        }
        catch (Exception exception)
        {
            if (instance._process.HasExited)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
            var logs = string.Join(" | ", instance.Logs.TakeLast(8));
            await instance.StopProcessAsync().ConfigureAwait(false);
            instance._process.Dispose();
            throw new InvalidOperationException(
                $"failed to start indicator host ({hostPath}): {exception.Message}; logs: {logs}",
                exception);
        }
    }

    /// <summary>等待客户端断开/host 退出；用于后台 watchdog。</summary>
    public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _process.WaitForExitAsync(cancellationToken);

    private static ProcessStartInfo BuildStartInfo(
        string hostPath,
        TipEndpoint endpoint,
        string token,
        string? userPluginDirectory,
        string? trustPath)
    {
        var isDll = string.Equals(Path.GetExtension(hostPath), ".dll", StringComparison.OrdinalIgnoreCase);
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
        if (!string.IsNullOrWhiteSpace(userPluginDirectory))
        {
            info.ArgumentList.Add("--plugins");
            info.ArgumentList.Add(userPluginDirectory);
        }
        if (!string.IsNullOrWhiteSpace(trustPath))
        {
            info.ArgumentList.Add("--trust");
            info.ArgumentList.Add(trustPath);
        }
        return info;
    }

    private static string? ResolveHostPath(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return Existing(requested);
        var fromEnvironment = Environment.GetEnvironmentVariable("TQSDK_INDICATOR_HOST");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Existing(fromEnvironment);
        }
        var executable = OperatingSystem.IsWindows()
            ? "TqSdk.IndicatorHost.exe"
            : "TqSdk.IndicatorHost";
        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDirectory, executable),
                     Path.Combine(baseDirectory, "host", executable),
                     Path.Combine(baseDirectory, "indicator-host", executable),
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
                    "TqSdk.IndicatorHost",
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
            if (_logs.Count > 500) _logs.RemoveAt(0);
        }
        LogLine?.Invoke(this, line);
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task StopProcessAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch
        {
            // Best effort.
        }
        if (_endpoint.Kind == TipTransportKind.UnixDomainSocket)
        {
            try
            {
                if (File.Exists(_endpoint.Address)) File.Delete(_endpoint.Address);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (Client is not null)
        {
            try
            {
                await Client.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Host may already be gone.
            }
            await Client.DisposeAsync();
            Client = null;
        }
        try
        {
            if (!_process.HasExited)
            {
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch
        {
            await StopProcessAsync();
        }
        _process.Dispose();
        if (_endpoint.Kind == TipTransportKind.UnixDomainSocket)
        {
            try
            {
                if (File.Exists(_endpoint.Address)) File.Delete(_endpoint.Address);
            }
            catch
            {
                // Best effort.
            }
        }
    }
}
