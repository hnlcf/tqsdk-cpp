using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using TqSdk.Supervisor;

namespace TqSdk.Accounts;

public sealed record AccountGatewayEndpoint(
    string AccountId,
    string Host,
    int Port,
    string Transport = "tcp");

public sealed record AccountGatewayStatus(
    string AccountId,
    string Status,
    string? LastError = null);

/// <summary>
/// 每个账户一个 tqsdk-gw 子进程。配置写入账户私有目录（0600），gateway
/// 运行期间保留以支持 supervisor 自动重启；停止时删除配置和 CTP flow 目录。
/// </summary>
public sealed class GatewaySupervisor : IAsyncDisposable
{
    private sealed class Entry
    {
        public required AccountRecord Account { get; init; }
        public required string Directory { get; init; }
        public required string ConfigPath { get; init; }
        public required string FlowPath { get; init; }
        public required AccountGatewayEndpoint Endpoint { get; init; }
        public required ChildProcessSupervisor Supervisor { get; init; }
        public string? LastError { get; set; }
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly string _stateDirectory;

    public GatewaySupervisor(string? gatewayBinary = null, string? stateDirectory = null)
    {
        GatewayBinary = gatewayBinary
                        ?? Environment.GetEnvironmentVariable("TQSDK_GW_BIN")
                        ?? ResolveGatewayBinary();
        _stateDirectory = stateDirectory
                          ?? Environment.GetEnvironmentVariable("TQSDK_ACCOUNT_STATE_DIR")
                          ?? Path.Combine(
                              Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                              "tqsdk", "board", "account-gateways");
    }

    public string GatewayBinary { get; }
    public string StateDirectory => _stateDirectory;

    public event Action<AccountGatewayStatus>? StatusChanged;

    public IReadOnlyList<AccountGatewayEndpoint> Endpoints
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values.Select(entry => entry.Endpoint).ToArray();
            }
        }
    }

    public AccountGatewayStatus GetStatus(string accountId) =>
        GetStatusCore(accountId);

    public async Task<AccountGatewayEndpoint> StartAsync(
        AccountRecord account,
        AccountSecret secret,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(secret);
        var id = AccountVault.NormalizeId(account.Id);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(id, out var existing)
                    && existing.Supervisor.Status == SupervisorStatus.Running)
                {
                    return existing.Endpoint;
                }
            }

            await StopCoreAsync(id).ConfigureAwait(false);
            var accountDirectory = Path.Combine(_stateDirectory, id);
            var flowDirectory = Path.Combine(accountDirectory, "ctp-flow");
            var logDirectory = Path.Combine(accountDirectory, "logs");
            System.IO.Directory.CreateDirectory(flowDirectory);
            System.IO.Directory.CreateDirectory(logDirectory);
            RestrictDirectory(_stateDirectory);
            RestrictDirectory(accountDirectory);
            RestrictDirectory(flowDirectory);
            var port = AllocateLoopbackPort();
            var configPath = Path.Combine(accountDirectory, "gw.toml");
            var config = GatewayConfigBuilder.Build(account, secret, port, flowDirectory);
            await File.WriteAllTextAsync(configPath, config, cancellationToken).ConfigureAwait(false);
            RestrictFile(configPath);

            var supervisor = new ChildProcessSupervisor(new SupervisorOptions
            {
                Name = "tq-gw-" + id,
                ExecutablePath = GatewayBinary,
                Arguments = ["-c", configPath],
                WorkingDirectory = accountDirectory,
                Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["TQSDK_LOG_LEVEL"] = "info",
                },
                LogDirectory = logDirectory,
                StartupTimeout = TimeSpan.FromSeconds(20),
                RestartDelay = TimeSpan.FromSeconds(2),
                MaxRestarts = 5,
            });
            var entry = new Entry
            {
                Account = account.Clone(),
                Directory = accountDirectory,
                ConfigPath = configPath,
                FlowPath = flowDirectory,
                Endpoint = new AccountGatewayEndpoint(id, "127.0.0.1", port),
                Supervisor = supervisor,
            };
            supervisor.StatusChanged += status =>
            {
                if (status == SupervisorStatus.Failed)
                {
                    AppLogSafe($"账户 {id} gateway 进入 Failed 状态");
                }
                StatusChanged?.Invoke(new AccountGatewayStatus(id, status.ToString(), entry.LastError));
            };
            supervisor.Error += exception =>
            {
                entry.LastError = exception.Message;
                AppLogSafe($"账户 {id} gateway: {exception.Message}");
                StatusChanged?.Invoke(
                    new AccountGatewayStatus(id, supervisor.Status.ToString(), exception.Message));
            };
            lock (_gate) _entries[id] = entry;

            try
            {
                await supervisor.StartAsync(cancellationToken).ConfigureAwait(false);
                await WaitForTcpAsync(
                    IPAddress.Loopback, port, supervisor, TimeSpan.FromSeconds(20), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                lock (_gate) _entries.TryRemove(id, out _);
                await supervisor.DisposeAsync().ConfigureAwait(false);
                TryDeleteFile(configPath);
                throw;
            }
            StatusChanged?.Invoke(new AccountGatewayStatus(id, "Running"));
            return entry.Endpoint;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(string accountId, CancellationToken cancellationToken = default)
    {
        var id = AccountVault.NormalizeId(accountId);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(id).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public bool IsRunning(string accountId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(accountId, out var entry)
                   && entry.Supervisor.Status == SupervisorStatus.Running;
        }
    }

    public string? GetLastError(string accountId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(accountId, out var entry) ? entry.LastError : null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var id in _entries.Keys.ToArray())
            {
                await StopCoreAsync(id).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycle.Release();
            _lifecycle.Dispose();
        }
    }

    private async Task StopCoreAsync(string id)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryRemove(id, out entry)) return;
        }
        try
        {
            await entry.Supervisor.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(entry.ConfigPath);
            TryDeleteDirectory(entry.FlowPath);
        }
        StatusChanged?.Invoke(new AccountGatewayStatus(id, "Stopped"));
    }

    private AccountGatewayStatus GetStatusCore(string accountId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(accountId, out var entry))
            {
                return new AccountGatewayStatus(accountId, "Stopped");
            }
            return new AccountGatewayStatus(
                accountId, entry.Supervisor.Status.ToString(), entry.LastError);
        }
    }

    private static async Task WaitForTcpAsync(
        IPAddress address,
        int port,
        ChildProcessSupervisor supervisor,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (supervisor.Status == SupervisorStatus.Failed)
            {
                throw new InvalidOperationException("gateway 启动失败，请查看账户日志", last);
            }
            try
            {
                using var client = new TcpClient(address.AddressFamily);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linked.CancelAfter(TimeSpan.FromMilliseconds(600));
                await client.ConnectAsync(address, port, linked.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is SocketException or OperationCanceledException)
            {
                last = exception;
            }
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("gateway 未在 20 秒内监听回环端口", last);
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string ResolveGatewayBinary()
    {
        var executable = OperatingSystem.IsWindows() ? "tqsdk-gw.exe" : "tqsdk-gw";
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, executable),
            Path.Combine(AppContext.BaseDirectory, "bin", executable),
            Path.Combine(Environment.CurrentDirectory, "build", executable),
            Path.Combine(Environment.CurrentDirectory, "build-package", executable),
        };
        return candidates.FirstOrDefault(File.Exists) ?? executable;
    }

    private static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[TqSdk.Accounts] chmod dir failed: {exception.Message}");
        }
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[TqSdk.Accounts] chmod file failed: {exception.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[TqSdk.Accounts] delete config failed: {exception.Message}");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path))
            {
                System.IO.Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[TqSdk.Accounts] delete flow dir failed: {exception.Message}");
        }
    }

    private static void AppLogSafe(string message) =>
        Debug.WriteLine($"[TqSdk.Accounts] {message}");
}
