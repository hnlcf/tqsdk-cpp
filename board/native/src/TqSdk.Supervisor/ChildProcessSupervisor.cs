using System.Diagnostics;
using System.Text;

namespace TqSdk.Supervisor;

public enum SupervisorStatus
{
    Stopped,
    Starting,
    Running,
    Failed,
    Stopping,
}

public sealed record SupervisorOptions
{
    public string Name { get; init; } = "process";
    public required string ExecutablePath { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    public Uri? HealthUri { get; init; }
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan HealthInterval { get; init; } = TimeSpan.FromMilliseconds(400);
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(2);
    public int MaxRestarts { get; init; } = 5;
    public string? LogDirectory { get; init; }
}

/// <summary>
/// C# replacement for the Tauri Rust supervisor. It owns the node/gateway
/// child process lifecycle, health handshake, restart policy and log fan-out.
/// </summary>
public sealed class ChildProcessSupervisor : IAsyncDisposable
{
    private readonly SupervisorOptions _options;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly HttpClient _healthClient;
    private readonly object _processGate = new();
    private readonly object _logGate = new();
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private Process? _process;
    private StreamWriter? _log;
    private TaskCompletionSource? _started;
    private int _status = (int)SupervisorStatus.Stopped;
    private int _restartCount;
    private bool _disposed;

    public ChildProcessSupervisor(SupervisorOptions options, HttpClient? healthClient = null)
    {
        _options = options;
        _healthClient = healthClient ?? new HttpClient
        {
            Timeout = options.HealthTimeout,
        };
    }

    public SupervisorStatus Status => (SupervisorStatus)Volatile.Read(ref _status);

    public event Action<SupervisorStatus>? StatusChanged;
    public event Action<string>? OutputLine;
    public event Action<Exception>? Error;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_monitorTask is not null) return;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _restartCount = 0;
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _monitorTask = RunAsync(_cts.Token);
            var started = _started;
            try
            {
                await started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await StopCoreAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync().ConfigureAwait(false);
        await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Process? process = null;
            try
            {
                SetStatus(SupervisorStatus.Starting);
                process = StartProcess(cancellationToken);
                await WaitUntilHealthyAsync(process, cancellationToken).ConfigureAwait(false);
                SetStatus(SupervisorStatus.Running);
                _started?.TrySetResult();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) break;
                SetStatus(SupervisorStatus.Failed);
                Error?.Invoke(new InvalidOperationException(
                    $"{_options.Name} exited with code {process.ExitCode}"));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SetStatus(SupervisorStatus.Failed);
                _started?.TrySetException(exception);
                Error?.Invoke(exception);
            }
            finally
            {
                if (process is { HasExited: false })
                {
                    KillProcess(process);
                }
                process?.Dispose();
            }

            if (cancellationToken.IsCancellationRequested) break;
            if (_restartCount >= _options.MaxRestarts) break;
            _restartCount++;
            try
            {
                await Task.Delay(_options.RestartDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            SetStatus(SupervisorStatus.Stopped);
        }
    }

    private Process StartProcess(CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo
        {
            FileName = _options.ExecutablePath,
            WorkingDirectory = _options.WorkingDirectory ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in _options.Arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in _options.Environment) info.Environment[key] = value;

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"failed to start {_options.Name}");
        }
        lock (_processGate)
        {
            _process = process;
        }
        OpenLog();
        _ = ReadLinesAsync(process.StandardOutput, cancellationToken);
        _ = ReadLinesAsync(process.StandardError, cancellationToken);
        return process;
    }

    private async Task WaitUntilHealthyAsync(Process process, CancellationToken cancellationToken)
    {
        if (_options.HealthUri is null) return;
        var deadline = DateTimeOffset.UtcNow + _options.StartupTimeout;
        Exception? lastError = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"{_options.Name} exited before health check (code {process.ExitCode})");
            }
            try
            {
                using var response = await _healthClient
                    .GetAsync(_options.HealthUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return;
                lastError = new HttpRequestException(
                    $"health check returned {(int)response.StatusCode}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                lastError = exception;
            }
            await Task.Delay(_options.HealthInterval, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"{_options.Name} did not become healthy within {_options.StartupTimeout}: {lastError?.Message}");
    }

    private async Task ReadLinesAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                WriteLog(line);
                OutputLine?.Invoke(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Process shutdown.
        }
        catch (Exception exception)
        {
            Error?.Invoke(exception);
        }
    }

    private async Task StopCoreAsync()
    {
        var cts = _cts;
        var monitor = _monitorTask;
        if (cts is null && monitor is null) return;
        SetStatus(SupervisorStatus.Stopping);
        cts?.Cancel();
        Process? process;
        lock (_processGate) process = _process;
        if (process is not null) KillProcess(process);
        if (monitor is not null)
        {
            try
            {
                await monitor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }
        cts?.Dispose();
        _cts = null;
        _monitorTask = null;
        lock (_processGate) _process = null;
        _started = null;
        CloseLog();
        SetStatus(SupervisorStatus.Stopped);
    }

    private void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception exception)
        {
            Error?.Invoke(exception);
        }
        lock (_processGate)
        {
            if (ReferenceEquals(_process, process)) _process = null;
        }
    }

    private void SetStatus(SupervisorStatus status)
    {
        var previous = Interlocked.Exchange(ref _status, (int)status);
        if (previous != (int)status) StatusChanged?.Invoke(status);
    }

    private void OpenLog()
    {
        if (string.IsNullOrWhiteSpace(_options.LogDirectory)) return;
        if (_log is not null) return;
        Directory.CreateDirectory(_options.LogDirectory);
        var path = Path.Combine(_options.LogDirectory, $"{_options.Name}.log");
        _log = new StreamWriter(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    private void WriteLog(string line)
    {
        lock (_logGate)
        {
            _log?.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {line}");
        }
    }

    private void CloseLog()
    {
        lock (_logGate)
        {
            _log?.Dispose();
            _log = null;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        _healthClient.Dispose();
        _lifecycleGate.Dispose();
    }
}
