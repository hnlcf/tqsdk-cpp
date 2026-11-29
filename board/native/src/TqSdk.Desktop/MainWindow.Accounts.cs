using Avalonia.Interactivity;
using TqSdk.Accounts;

namespace TqSdk.Desktop;

public partial class MainWindow
{
    private AccountWorkspace? _accountWorkspace;
    private bool _accountAutoStarting;

    internal AccountWorkspace? AccountWorkspaceForTests => _accountWorkspace;

    private void InitializeAccountWorkspace()
    {
        if (_trading is null || _accountWorkspace is not null) return;
        _accountWorkspace = new AccountWorkspace(_trading);
        _ = AutoStartVaultAccountsAsync();
    }

    private async Task AutoStartVaultAccountsAsync()
    {
        if (_accountWorkspace is null || _accountAutoStarting) return;
        _accountAutoStarting = true;
        try
        {
            IReadOnlyList<AccountRecord> accounts;
            try
            {
                accounts = _accountWorkspace.LoadAccounts();
            }
            catch (Exception exception)
            {
                StatusText.Text = "账户保险箱读取失败: " + exception.Message;
                AppLog.Warn("Accounts", "vault load failed", exception);
                return;
            }
            if (accounts.All(account => !account.Enabled)) return;
            AppLog.Info("Accounts", $"auto-start enabled accounts={accounts.Count(item => item.Enabled)}");
            await _accountWorkspace.AutoStartEnabledAsync();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => _ = RefreshAfterAccountChangeAsync());
        }
        catch (Exception exception)
        {
            AppLog.Warn("Accounts", "auto-start failed", exception);
        }
        finally
        {
            _accountAutoStarting = false;
        }
    }

    private async void OnAccountManagerClick(object? sender, RoutedEventArgs e) =>
        await OpenAccountManagerAsync();

    private async Task OpenAccountManagerAsync()
    {
        if (_accountWorkspace is null)
        {
            StatusText.Text = "账户管理不可用：node 未连接";
            return;
        }
        try
        {
            await AccountManagerWindow.ShowAsync(this, _accountWorkspace);
            await RefreshAfterAccountChangeAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = "账户管理失败: " + exception.Message;
            AppLog.Warn("Accounts", "account manager failed", exception);
        }
    }

    private async void OnAccountSummaryClick(object? sender, RoutedEventArgs e) =>
        await OpenAccountSummaryAsync();

    private async Task OpenAccountSummaryAsync()
    {
        if (_accountWorkspace is null)
        {
            StatusText.Text = "账户汇总不可用：node 未连接";
            return;
        }
        try
        {
            await AccountSummaryWindow.ShowAsync(this, _accountWorkspace);
        }
        catch (Exception exception)
        {
            StatusText.Text = "账户汇总失败: " + exception.Message;
            AppLog.Warn("Accounts", "account summary failed", exception);
        }
    }

    private async void OnSettlementClick(object? sender, RoutedEventArgs e) =>
        await OpenSettlementAsync();

    private async Task OpenSettlementAsync()
    {
        if (_accountWorkspace is null)
        {
            StatusText.Text = "结算单不可用：node 未连接";
            return;
        }
        try
        {
            var (id, label) = CurrentAccountIdentity();
            await SettlementWindow.ShowAsync(this, _accountWorkspace, id, label);
        }
        catch (Exception exception)
        {
            StatusText.Text = "结算单失败: " + exception.Message;
            AppLog.Warn("Settlement", "settlement window failed", exception);
        }
    }

    private async void OnTransferClick(object? sender, RoutedEventArgs e) =>
        await OpenTransferAsync();

    private async Task OpenTransferAsync()
    {
        if (_accountWorkspace is null)
        {
            StatusText.Text = "银期转账不可用：node 未连接";
            return;
        }
        try
        {
            var (id, label) = CurrentAccountIdentity();
            var captureAccount = Environment.GetEnvironmentVariable("TQSDK_CAPTURE_ACCOUNT");
            if (!string.IsNullOrWhiteSpace(captureAccount))
            {
                var captureRecord = _accountWorkspace.FindAccount(captureAccount);
                if (captureRecord is not null)
                {
                    id = captureRecord.Id;
                    label = captureRecord.Label;
                }
            }
            var record = _accountWorkspace.FindAccount(id)
                         ?? new AccountRecord { Id = id, Label = label };
            await TransferWindow.ShowAsync(this, _accountWorkspace, record);
        }
        catch (Exception exception)
        {
            StatusText.Text = "银期转账失败: " + exception.Message;
            AppLog.Warn("Transfer", "transfer window failed", exception);
        }
    }

    private (string Id, string Label) CurrentAccountIdentity()
    {
        var id = _account ?? _accounts?.Default ?? "default";
        var record = _accountWorkspace?.FindAccount(id);
        return (id, record?.Label ?? id);
    }

    private void ScheduleCaptureWindows()
    {
        if (_accountWorkspace is null) return;
        var manager = Environment.GetEnvironmentVariable("TQSDK_OPEN_ACCOUNT_MANAGER") == "1";
        var summary = Environment.GetEnvironmentVariable("TQSDK_OPEN_ACCOUNT_SUMMARY") == "1";
        var settlement = Environment.GetEnvironmentVariable("TQSDK_OPEN_SETTLEMENT") == "1";
        var transfer = Environment.GetEnvironmentVariable("TQSDK_OPEN_TRANSFER") == "1";
        if (!manager && !summary && !settlement && !transfer) return;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (_accountWorkspace is null) return;
            var (id, label) = CurrentAccountIdentity();
            var captureAccount = Environment.GetEnvironmentVariable("TQSDK_CAPTURE_ACCOUNT");
            if (!string.IsNullOrWhiteSpace(captureAccount))
            {
                var captureRecord = _accountWorkspace.FindAccount(captureAccount);
                if (captureRecord is not null)
                {
                    id = captureRecord.Id;
                    label = captureRecord.Label;
                }
            }
            var record = _accountWorkspace.FindAccount(id)
                         ?? new AccountRecord { Id = id, Label = label };
            if (manager) AccountManagerWindow.CreateForCapture(_accountWorkspace).Show(this);
            if (summary) AccountSummaryWindow.CreateForCapture(_accountWorkspace).Show(this);
            if (settlement)
            {
                SettlementWindow.CreateForCapture(_accountWorkspace, id, label).Show(this);
            }
            if (transfer) TransferWindow.CreateForCapture(_accountWorkspace, record).Show(this);
        }, TimeSpan.FromSeconds(3));
    }

    private async Task RefreshAfterAccountChangeAsync()
    {
        if (_accountWorkspace is null) return;
        try
        {
            await _accountWorkspace.GetNodeAccountsAsync();
        }
        catch (Exception exception)
        {
            AppLog.Warn("Accounts", "node account refresh failed", exception);
        }
        await LoadTradingAsync();
    }
}
