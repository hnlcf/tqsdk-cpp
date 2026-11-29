using TqSdk.Accounts;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;
using TqSdk.Trading.Client;

namespace TqSdk.Desktop;

internal sealed record AccountRuntimeStatus(
    string AccountId,
    string Status,
    string? Error = null,
    bool NodeReady = false,
    bool NodePrimary = false);

/// <summary>
/// 客户端多账户编排：保险箱 → 每账户 gateway → node 动态账户注册。
/// 单个账户失败只记录在该账户状态上，不阻塞其他账户。
/// </summary>
internal sealed class AccountWorkspace : IAsyncDisposable
{
    private readonly AccountVault _vault;
    private readonly GatewaySupervisor _gateways;
    private readonly TqSdkTradingClient _node;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, AccountRuntimeStatus> _statuses =
        new(StringComparer.Ordinal);

    public AccountWorkspace(
        TqSdkTradingClient node,
        AccountVault? vault = null,
        GatewaySupervisor? gateways = null)
    {
        _node = node;
        _vault = vault ?? new AccountVault();
        _gateways = gateways ?? new GatewaySupervisor();
        _gateways.StatusChanged += status =>
        {
            var changed = false;
            lock (_gate)
            {
                var previous = _statuses.GetValueOrDefault(status.AccountId);
                var next = new AccountRuntimeStatus(
                    status.AccountId,
                    status.Status,
                    status.LastError ?? previous?.Error,
                    previous?.NodeReady ?? false,
                    previous?.NodePrimary ?? false);
                if (previous != next)
                {
                    _statuses[status.AccountId] = next;
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        };
    }

    public string VaultPath => _vault.VaultPath;
    public string GatewayStateDirectory => _gateways.StateDirectory;
    internal TqSdkTradingClient Node => _node;
    public event Action? Changed;

    public IReadOnlyList<AccountRecord> LoadAccounts() => _vault.Load();

    public AccountRecord? FindAccount(string id) => _vault.Find(id);

    public bool IsRunning(string id) => _gateways.IsRunning(AccountVault.NormalizeId(id));

    public AccountSecret GetSecret(string id) => _vault.GetSecret(id);

    public bool HasAuthorizationCode(string id) => _vault.HasAuthorizationCode(id);

    public bool VerifyAuthorizationCode(string id, string code) =>
        _vault.VerifyAuthorizationCode(id, code);

    public void SetAuthorizationCode(string id, string? code)
    {
        _vault.SetAuthorizationCode(id, code);
        Changed?.Invoke();
    }

    public AccountRuntimeStatus GetStatus(string id)
    {
        lock (_gate)
        {
            return _statuses.TryGetValue(id, out var status)
                ? status
                : new AccountRuntimeStatus(id, "Stopped");
        }
    }

    public AccountRecord SaveAccount(AccountInput input)
    {
        var record = _vault.Upsert(input);
        Changed?.Invoke();
        return record;
    }

    public async Task StartAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var id = AccountVault.NormalizeId(accountId);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = _vault.Find(id)
                         ?? throw new KeyNotFoundException($"账户 {id} 不存在");
            var secret = _vault.GetSecret(id);
            SetStatus(id, "Starting", null);
            try
            {
                var endpoint = await _gateways.StartAsync(record, secret, cancellationToken)
                    .ConfigureAwait(false);
                await EnsureNodeAccountAsync(record, endpoint, cancellationToken)
                    .ConfigureAwait(false);
                SetStatus(id, "Running", null);
            }
            catch (Exception exception)
            {
                SetStatus(id, "Failed", exception.Message);
                try
                {
                    await _gateways.StopAsync(id, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // 保留原始错误。
                }
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(
        string accountId,
        bool unregisterFromNode = true,
        CancellationToken cancellationToken = default)
    {
        var id = AccountVault.NormalizeId(accountId);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetStatus(id, "Stopping", null);
            if (unregisterFromNode)
            {
                try
                {
                    await _node.DeleteAccountAsync(id, cancellationToken).ConfigureAwait(false);
                }
                catch (TqSdkHttpException exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // 已经不在 node。
                }
                catch (Exception exception)
                {
                    SetStatus(id, "Stopped", "node 注销失败: " + exception.Message);
                    await _gateways.StopAsync(id, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            await _gateways.StopAsync(id, cancellationToken).ConfigureAwait(false);
            SetStatus(id, "Stopped", null);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
    {
        var id = AccountVault.NormalizeId(accountId);
        if (_gateways.IsRunning(id))
        {
            await StopAsync(id, unregisterFromNode: true, cancellationToken).ConfigureAwait(false);
        }
        _vault.Remove(id);
        lock (_gate) _statuses.Remove(id);
        Changed?.Invoke();
    }

    public async Task<AccountRuntimeStatus> TestAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        await StartAsync(accountId, cancellationToken).ConfigureAwait(false);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var accounts = await _node.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
            var info = accounts.Accounts.FirstOrDefault(
                item => string.Equals(item.AccountId, accountId, StringComparison.Ordinal));
            if (info is not null)
            {
                var status = new AccountRuntimeStatus(
                    accountId,
                    info.Ready ? "Ready" : "Connecting",
                    null,
                    info.Ready,
                    info.Primary);
                lock (_gate) _statuses[accountId] = status;
                if (info.Ready)
                {
                    Changed?.Invoke();
                    return status;
                }
            }
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("账户已接入 node，但 20 秒内未进入 ready 状态");
    }

    /// <summary>日盘/夜盘开盘前重连所有启用账户；08:30/20:30 常驻调度调用。</summary>
    public async Task ReconnectEnabledAsync(CancellationToken cancellationToken = default)
    {
        foreach (var account in _vault.Load().Where(account => account.Enabled))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (_gateways.IsRunning(account.Id))
                {
                    await StopAsync(account.Id, unregisterFromNode: true, cancellationToken)
                        .ConfigureAwait(false);
                }
                await StartAsync(account.Id, cancellationToken).ConfigureAwait(false);
                AppLog.Info("Accounts", $"scheduled reconnect {account.Id}");
            }
            catch (Exception exception)
            {
                SetStatus(account.Id, "Failed", "定时重连失败: " + exception.Message);
                AppLog.Warn("Accounts", $"scheduled reconnect {account.Id} failed", exception);
            }
        }
    }

    public async Task AutoStartEnabledAsync(CancellationToken cancellationToken = default)
    {
        foreach (var account in _vault.Load().Where(account => account.Enabled))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await StartAsync(account.Id, cancellationToken).ConfigureAwait(false);
                AppLog.Info("Accounts", $"auto-started {account.Id}");
            }
            catch (Exception exception)
            {
                SetStatus(account.Id, "Failed", exception.Message);
                AppLog.Warn("Accounts", $"auto-start {account.Id} failed", exception);
            }
        }
    }

    public async Task<AccountsResponseDto> GetNodeAccountsAsync(
        CancellationToken cancellationToken = default)
    {
        var accounts = await _node.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        lock (_gate)
        {
            foreach (var info in accounts.Accounts)
            {
                var previous = _statuses.GetValueOrDefault(info.AccountId);
                var next = new AccountRuntimeStatus(
                    info.AccountId,
                    info.Ready ? "Ready" : previous?.Status ?? "Connected",
                    previous?.Error,
                    info.Ready,
                    info.Primary);
                if (previous != next)
                {
                    _statuses[info.AccountId] = next;
                    changed = true;
                }
            }
        }
        if (changed) Changed?.Invoke();
        return accounts;
    }

    public Task<PortfolioResponseDto> GetPortfolioAsync(
        CancellationToken cancellationToken = default) =>
        _node.GetPortfolioAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _gateways.DisposeAsync().ConfigureAwait(false);
        _lifecycle.Dispose();
    }

    private async Task EnsureNodeAccountAsync(
        AccountRecord record,
        AccountGatewayEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        var accounts = await _node.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        var existing = accounts.Accounts.FirstOrDefault(
            item => string.Equals(item.AccountId, record.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (existing.Primary)
            {
                throw new InvalidOperationException(
                    $"账户 ID {record.Id} 与 node 主账户冲突，请改用其他 ID");
            }
            await _node.DeleteAccountAsync(record.Id, cancellationToken).ConfigureAwait(false);
        }

        var response = await _node.CreateAccountAsync(new AccountRegistrationRequestDto
        {
            Id = record.Id,
            Label = record.Label,
            Ipc = new IpcEndpointDto
            {
                Transport = endpoint.Transport,
                TcpHost = endpoint.Host,
                TcpPort = endpoint.Port,
                Encoding = "msgpack",
            },
        }, cancellationToken).ConfigureAwait(false);
        var changed = false;
        lock (_gate)
        {
            var next = new AccountRuntimeStatus(
                record.Id,
                response.Ready ? "Ready" : "Connected",
                null,
                response.Ready,
                response.Primary);
            var previous = _statuses.GetValueOrDefault(record.Id);
            if (previous != next)
            {
                _statuses[record.Id] = next;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    private void SetStatus(string id, string status, string? error)
    {
        var changed = false;
        lock (_gate)
        {
            var previous = _statuses.GetValueOrDefault(id);
            var next = new AccountRuntimeStatus(
                id,
                status,
                error,
                previous?.NodeReady ?? false,
                previous?.NodePrimary ?? false);
            if (previous != next)
            {
                _statuses[id] = next;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }
}
