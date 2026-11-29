using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Accounts;
using TqSdk.Contracts;
using TqSdk.Table;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record TransferSerialRow(
    string Time,
    string Direction,
    string BankAccount,
    double? Amount,
    string Status);

/// <summary>
/// CTP 银期转账：银行/签约账户查询、银行资金查询、转入/转出、流水核对。
/// 转账默认关闭；提交前二次确认，超时后不自动重试并要求先核对流水。
/// </summary>
internal sealed class TransferWindow : Window
{
    private readonly AccountWorkspace _workspace;
    private readonly AccountRecord _account;
    private readonly ComboBox _bankPicker = new()
    {
        MinWidth = 210,
        Height = 28,
    };
    private readonly ComboBox _registrationPicker = new()
    {
        MinWidth = 260,
        Height = 28,
    };
    private readonly ComboBox _direction = new()
    {
        ItemsSource = new[] { "银行 → 期货", "期货 → 银行" },
        SelectedIndex = 0,
        MinWidth = 130,
        Height = 28,
    };
    private readonly TextBox _bankId = Field("银行代码");
    private readonly TextBox _bankBranch = Field("银行分支代码");
    private readonly TextBox _bankAccount = Field("银行账号");
    private readonly TextBox _bankPassword = SecretField("银行密码");
    private readonly TextBox _customerName = Field("客户姓名（可空）");
    private readonly TextBox _idCardType = Field("证件类型代码（默认 1）");
    private readonly TextBox _idCardNo = Field("证件号码（可空）");
    private readonly NumericUpDown _amount = new()
    {
        Minimum = 0.01m,
        Maximum = 1_000_000_000m,
        Increment = 1000m,
        Value = 1000m,
        FormatString = "0.00",
        Width = 180,
        Height = 28,
    };
    private readonly TextBlock _balance = new()
    {
        Foreground = AppTheme.Gold,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TextBlock _status = new()
    {
        Foreground = AppTheme.Muted,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 32,
    };
    private readonly TextBlock _limits = new()
    {
        Foreground = AppTheme.Muted,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TradingTableView<TransferSerialRow> _serialTable;
    private readonly List<Button> _buttons = [];
    private readonly List<TransferBankDto> _banks = [];
    private readonly List<BankRegistrationDto> _registrations = [];
    private Button? _submitButton;
    private Button? _resetButton;
    private string? _pendingKey;
    private bool _uncertain;
    private bool _busy;

    private TransferWindow(AccountWorkspace workspace, AccountRecord account)
    {
        _workspace = workspace;
        _account = account;
        Title = "银期转账 · " + account.Label;
        Width = 1040;
        Height = 780;
        MinWidth = 840;
        MinHeight = 600;
        Background = AppTheme.Background;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _direction.SelectedIndex = 0;
        _bankPicker.ItemTemplate = new FuncDataTemplate<TransferBankDto>(
            (bank, _) => new TextBlock
            {
                Text = bank is null
                    ? ""
                    : string.IsNullOrWhiteSpace(bank.BankName)
                        ? $"{bank.BankId} / {bank.BankBranchId}"
                        : $"{bank.BankName} ({bank.BankId})",
            },
            supportsRecycling: true);
        _registrationPicker.ItemTemplate = new FuncDataTemplate<BankRegistrationDto>(
            (item, _) => new TextBlock
            {
                Text = item is null
                    ? ""
                    : $"{item.BankAccount} · {item.BankId} / {item.BankBranchId}",
            },
            supportsRecycling: true);
        _bankPicker.SelectionChanged += (_, _) => ApplySelectedBank();
        _registrationPicker.SelectionChanged += (_, _) => ApplySelectedRegistration();

        _serialTable = new TradingTableView<TransferSerialRow>(
            "transfer-serial",
            new TableColumn<TransferSerialRow>[]
            {
                new() { Key = "time", Header = "时间", Width = 150, Value = row => row.Time },
                new() { Key = "direction", Header = "方向", Width = 110, Value = row => row.Direction },
                new() { Key = "bank", Header = "银行账号", Width = 170, Value = row => row.BankAccount },
                new()
                {
                    Key = "amount",
                    Header = "金额",
                    Width = 120,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Amount ?? double.NaN,
                    Format = "N2",
                },
                new() { Key = "status", Header = "状态", Width = 260, Value = row => row.Status },
            },
            rowKey: row => row.Time + "|" + row.BankAccount + "|" + row.Amount,
            theme: AppTheme.TableTheme);
        _serialTable.SetEmptyText("暂无转账流水");

        var header = new TextBlock
        {
            Text = $"{account.Label} · {account.Id} · CTP 银期转账",
            FontSize = UiTokens.Fonts.Section,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Text,
        };
        var disabled = account.AllowTransfer
            ? null
            : new TextBlock
            {
                Text = "该账户未开启银期转账；请先在账户管理中勾选“允许银期转账”。",
                Foreground = AppTheme.Down,
                TextWrapping = TextWrapping.Wrap,
            };

        var bankRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _bankPicker, _registrationPicker, ActionButton("刷新银行", RefreshBanksAsync) },
        };
        var form = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Row("银行", bankRow),
                Row("银行代码", _bankId),
                Row("分支代码", _bankBranch),
                Row("银行账号", _bankAccount),
                Row("银行密码", _bankPassword),
                Row("客户/证件", new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { _customerName, _idCardType, _idCardNo },
                }),
                Row("方向", _direction),
                Row("金额", new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        _amount,
                        ActionButton("查询银行资金", QueryBalanceAsync),
                        ActionButton("刷新流水", RefreshSerialAsync),
                    },
                }),
                _balance,
                _limits,
                _status,
            },
        };
        _submitButton = ActionButton("确认转账", SubmitTransferAsync);
        _resetButton = ActionButton("结果不确定？重置提交", () =>
        {
            ResetSubmission();
            return Task.CompletedTask;
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _submitButton, _resetButton },
        };
        form.Children.Add(actions);
        if (!account.AllowTransfer && _submitButton is not null)
        {
            _submitButton.IsEnabled = false;
        }
        if (_resetButton is not null) _resetButton.IsEnabled = false;

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            Margin = new Thickness(14),
        };
        root.Children.Add(header);
        if (disabled is not null)
        {
            Grid.SetRow(disabled, 1);
            root.Children.Add(disabled);
        }
        var formBorder = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12),
            Child = form,
            Margin = new Thickness(0, 8, 0, 8),
        };
        Grid.SetRow(formBorder, 2);
        root.Children.Add(formBorder);
        var serialHeader = new TextBlock
        {
            Text = "转账流水",
            Foreground = AppTheme.Gold,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 2),
        };
        Grid.SetRow(serialHeader, 3);
        root.Children.Add(serialHeader);
        var tableHost = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        tableHost.Children.Add(new TextBlock { Text = "" });
        var serialBorder = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4),
            Margin = new Thickness(0, 4, 0, 0),
            Child = _serialTable,
        };
        Grid.SetRow(serialBorder, 4);
        root.Children.Add(serialBorder);
        Content = root;
        Loaded += async (_, _) =>
        {
            await RefreshLimitsAsync();
            await RefreshBanksAsync();
            await RefreshSerialAsync();
        };
    }

    public static Task ShowAsync(Window owner, AccountWorkspace workspace, AccountRecord account) =>
        new TransferWindow(workspace, account).ShowDialog(owner);

    internal static TransferWindow CreateForCapture(AccountWorkspace workspace, AccountRecord account) =>
        new(workspace, account);

    private void ApplySelectedBank()
    {
        if (_bankPicker.SelectedItem is not TransferBankDto bank) return;
        _bankId.Text = bank.BankId;
        _bankBranch.Text = bank.BankBranchId;
        _ = RefreshRegistrationsAsync(bank.BankId);
    }

    private void ApplySelectedRegistration()
    {
        if (_registrationPicker.SelectedItem is not BankRegistrationDto item) return;
        _bankId.Text = item.BankId;
        _bankBranch.Text = item.BankBranchId;
        _bankAccount.Text = item.BankAccount;
        _customerName.Text = item.CustomerName;
        _idCardType.Text = item.IdCardType;
        _idCardNo.Text = item.IdCardNo;
    }

    private async Task RefreshLimitsAsync()
    {
        try
        {
            var limits = await _workspace.Node.GetTransferLimitsAsync(_account.Id);
            var max = limits.MaxAmount > 0 ? limits.MaxAmount.ToString("N2") : "未限制";
            var daily = limits.DailyLimit > 0 ? limits.DailyLimit.ToString("N2") : "未限制";
            _limits.Text =
                $"限额：单笔 {max} · 日累计 {limits.DailyUsed:N2}/{daily}（由 node 环境变量配置）";
        }
        catch (Exception exception)
        {
            _limits.Text = "限额信息不可用: " + exception.Message;
            AppLog.Warn("Transfer", "transfer limits failed", exception);
        }
    }

    private async Task RefreshBanksAsync()
    {
        await RunBusyAsync(async () =>
        {
            _status.Text = "查询可转账银行…";
            var response = await _workspace.Node.GetTransferBanksAsync(_account.Id);
            _banks.Clear();
            _banks.AddRange(response.Banks);
            _bankPicker.ItemsSource = _banks.ToArray();
            if (_banks.Count > 0)
            {
                _bankPicker.SelectedIndex = 0;
                await RefreshRegistrationsAsync(_banks[0].BankId);
            }
            _status.Text = _banks.Count == 0
                ? "CTP 未返回可转账银行；请确认账户已开通银期"
                : $"已加载 {_banks.Count} 家银行";
        });
    }

    private async Task RefreshRegistrationsAsync(string bankId)
    {
        try
        {
            var response = await _workspace.Node.GetBankRegistrationsAsync(_account.Id, bankId);
            _registrations.Clear();
            _registrations.AddRange(response.Accounts);
            _registrationPicker.ItemsSource = _registrations.ToArray();
            if (_registrations.Count > 0) _registrationPicker.SelectedIndex = 0;
        }
        catch (Exception exception)
        {
            _status.Text = "银行签约账户查询失败: " + exception.Message;
        }
    }

    private async Task QueryBalanceAsync()
    {
        if (string.IsNullOrWhiteSpace(_bankPassword.Text))
        {
            _status.Text = "查询银行资金需要银行密码";
            return;
        }
        await RunBusyAsync(async () =>
        {
            _status.Text = "查询银行资金…";
            var balance = await _workspace.Node.QueryBankBalanceAsync(
                new BankBalanceRequestDto
                {
                    BankId = _bankId.Text ?? "",
                    BankBranchId = _bankBranch.Text ?? "",
                    BankAccount = _bankAccount.Text ?? "",
                    BankPassword = _bankPassword.Text ?? "",
                    CustomerName = _customerName.Text ?? "",
                    IdCardType = string.IsNullOrWhiteSpace(_idCardType.Text)
                        ? "1"
                        : _idCardType.Text!,
                    IdCardNo = _idCardNo.Text ?? "",
                },
                _account.Id);
            _balance.Text =
                $"银行可用 {FormatMoney(balance.BankAvailable)} · "
                + $"可取 {FormatMoney(balance.BankFetch)} · {balance.Currency}";
            _status.Text = "银行资金查询完成";
        });
    }

    private async Task SubmitTransferAsync()
    {
        if (!_account.AllowTransfer)
        {
            _status.Text = "该账户未开启银期转账";
            return;
        }
        if (_uncertain)
        {
            _status.Text = "上次转账结果不确定；请先核对流水，确认未成功后再重置提交";
            return;
        }
        var bankId = (_bankId.Text ?? "").Trim();
        var bankAccount = (_bankAccount.Text ?? "").Trim();
        var password = _bankPassword.Text ?? "";
        if (bankId.Length == 0 || bankAccount.Length == 0 || password.Length == 0)
        {
            _status.Text = "银行代码、银行账号、银行密码不能为空";
            return;
        }
        var bankToFuture = _direction.SelectedIndex == 0;
        var amount = (double)(_amount.Value ?? 0m);
        var confirmed = await ConfirmWindow.ShowAsync(
            this,
            "确认银期转账",
            $"账户 {_account.Label}（{_account.Id}）\n"
            + $"方向 {(bankToFuture ? "银行 → 期货" : "期货 → 银行")}\n"
            + $"银行 {bankId} / {bankAccount}\n金额 {amount:N2}\n\n"
            + "请确认银行密码和金额正确；转账提交后不可撤销。",
            "确认转账");
        if (!confirmed) return;
        if (!await AuthorizationWindow.ShowAsync(
                this, _workspace, _account.Id, "银期转账"))
        {
            return;
        }
        _pendingKey ??= Guid.NewGuid().ToString("N");
        await RunBusyAsync(async () =>
        {
            _status.Text = "提交银期转账…";
            try
            {
                var result = await _workspace.Node.SubmitTransferAsync(
                    new TransferRequestDto
                    {
                        Direction = bankToFuture ? "bank_to_future" : "future_to_bank",
                        BankId = bankId,
                        BankBranchId = (_bankBranch.Text ?? "").Trim(),
                        BankAccount = bankAccount,
                        BankPassword = password,
                        Amount = amount,
                        CustomerName = _customerName.Text ?? "",
                        IdCardType = string.IsNullOrWhiteSpace(_idCardType.Text)
                            ? "1"
                            : _idCardType.Text!,
                        IdCardNo = _idCardNo.Text ?? "",
                        IdempotencyKey = _pendingKey,
                    },
                    _account.Id);
                _status.Text = result.Success
                    ? $"转账成功 · 流水 {result.PlateSerial} · {result.TradeDate} {result.TradeTime}"
                    : "转账结果尚未确认";
                _pendingKey = null;
                _uncertain = false;
                if (_resetButton is not null) _resetButton.IsEnabled = false;
                await LoadSerialAsync();
                await RefreshLimitsAsync();
            }
            catch (Exception exception)
            {
                _uncertain = true;
                _status.Text =
                    "转账结果不确定，请先查询流水，不要重复提交。\n"
                    + "确认流水未出现后再点“重置提交”。错误: " + exception.Message;
                if (_resetButton is not null) _resetButton.IsEnabled = true;
            }
        });
    }

    private void ResetSubmission()
    {
        _pendingKey = null;
        _uncertain = false;
        if (_resetButton is not null) _resetButton.IsEnabled = false;
        _status.Text = "已重置提交状态；请先确认流水未出现";
    }

    private async Task RefreshSerialAsync() => await RunBusyAsync(LoadSerialAsync);

    private async Task LoadSerialAsync()
    {
        _status.Text = "查询转账流水…";
        var response = await _workspace.Node.GetTransferSerialAsync(
            _account.Id,
            string.IsNullOrWhiteSpace(_bankId.Text) ? null : _bankId.Text);
        _serialTable.SetRows(response.Transactions.Select(item => new TransferSerialRow(
            $"{item.TradeDate} {item.TradeTime}",
            DirectionText(item.TradeCode),
            item.BankAccount,
            item.Amount,
            string.IsNullOrWhiteSpace(item.ErrorMsg)
                ? "成功"
                : $"失败 {item.ErrorId}: {item.ErrorMsg}")).ToArray());
        _status.Text = $"转账流水 {response.Transactions.Count} 条";
    }

    private static string DirectionText(string tradeCode) => tradeCode switch
    {
        "202001" => "银行 → 期货",
        "202002" => "期货 → 银行",
        _ => tradeCode,
    };

    private Button ActionButton(string text, Func<Task> action)
    {
        var button = new Button
        {
            Content = text,
            Height = 28,
            Padding = new Thickness(10, 0),
            FontSize = UiTokens.Fonts.Label,
        };
        button.Click += async (_, _) =>
        {
            if (_busy) return;
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                _status.Text = exception.Message;
                AppLog.Warn("Transfer", "transfer action failed", exception);
            }
        };
        _buttons.Add(button);
        return button;
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        foreach (var button in _buttons) button.IsEnabled = false;
        if (_submitButton is not null) _submitButton.IsEnabled = _account.AllowTransfer && !_uncertain;
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            _status.Text = exception.Message;
            AppLog.Warn("Transfer", "transfer request failed", exception);
        }
        finally
        {
            _busy = false;
            foreach (var button in _buttons) button.IsEnabled = true;
            if (_submitButton is not null) _submitButton.IsEnabled = _account.AllowTransfer && !_uncertain;
        }
    }

    private static Control Row(string label, Control editor)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("95,*"),
        };
        grid.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return grid;
    }

    private static TextBox Field(string watermark) => new()
    {
        MinWidth = 180,
        Height = 28,
        FontSize = UiTokens.Fonts.Body,
        PlaceholderText = watermark,
    };

    private static TextBox SecretField(string watermark) => new()
    {
        MinWidth = 180,
        Height = 28,
        FontSize = UiTokens.Fonts.Body,
        PasswordChar = '●',
        PlaceholderText = watermark,
    };

    private static string FormatMoney(double? value) =>
        value is { } number && double.IsFinite(number) ? number.ToString("N2") : "--";
}
