using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Accounts;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record AccountListItem(
    string Id,
    string Title,
    string Status,
    AccountRecord Record)
{
    public override string ToString() => $"{Title} · {Status}";
}

/// <summary>本地账户管理器：凭据保险箱、每账户 gateway 登录与节点注册。</summary>
internal sealed class AccountManagerWindow : Window
{
    private readonly AccountWorkspace _workspace;
    private readonly ObservableCollection<AccountListItem> _items = [];
    private readonly ListBox _list = new();
    private readonly TextBox _id = Field();
    private readonly TextBox _label = Field();
    private readonly TextBox _group = Field();
    private readonly TextBox _brokerId = Field();
    private readonly TextBox _brokerName = Field();
    private readonly TextBox _userId = Field();
    private readonly TextBox _appId = Field();
    private readonly TextBox _tdFront = Field();
    private readonly TextBox _mdFront = Field();
    private readonly TextBox _password = SecretField("留空保持已保存密码");
    private readonly TextBox _authCode = SecretField("留空保持已保存授权码");
    private readonly TextBox _localAuthCode = SecretField("留空保持已保存授权码");
    private readonly CheckBox _clearLocalAuth = new() { Content = "清除已保存授权码" };
    private readonly TextBox _tqBrokerName = Field();
    private readonly TextBox _tqUserId = Field();
    private readonly TextBox _tqBrokerId = Field();
    private readonly TextBox _tqTdFront = Field();
    private readonly TextBox _tqPassword = SecretField("留空保持已保存密码");
    private readonly TextBox _tqAuthUser = Field();
    private readonly TextBox _tqAuthPassword = SecretField("TQ 登录密码");
    private readonly TextBox _tqAuthUrl = Field();
    private readonly ComboBox _type = new()
    {
        ItemsSource = new[] { "CTP", "TQ" },
        SelectedIndex = 0,
        MinWidth = 160,
    };
    private readonly CheckBox _enabled = new() { Content = "启用并在客户端启动时自动连接", IsChecked = true };
    private readonly CheckBox _allowTransfer = new() { Content = "允许银期转账（F2 默认关闭）" };
    private readonly TextBlock _status = new()
    {
        Foreground = AppTheme.Muted,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 34,
    };
    private readonly Border _ctpSection;
    private readonly Border _tqSection;
    private readonly List<Button> _busyButtons = [];
    private bool _editingExisting;
    private bool _busy;

    private AccountManagerWindow(AccountWorkspace workspace)
    {
        _workspace = workspace;
        Title = "账户管理";
        Width = 1040;
        Height = 700;
        MinWidth = 860;
        MinHeight = 560;
        Background = AppTheme.Background;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list.ItemTemplate = new FuncDataTemplate<AccountListItem>(
            (row, _) => new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock
                    {
                        Text = row.Title,
                        Foreground = AppTheme.Text,
                        FontSize = UiTokens.Fonts.Body,
                    },
                    new TextBlock
                    {
                        Text = row.Status,
                        Foreground = AppTheme.Muted,
                        FontSize = UiTokens.Fonts.Caption,
                    },
                },
            },
            supportsRecycling: true);
        _list.ItemsSource = _items;
        _list.SelectionChanged += (_, _) => LoadSelected();

        _ctpSection = Section("CTP 直连", new Control[]
        {
            Row("期货公司代码", _brokerId),
            Row("经纪商名称", _brokerName),
            Row("资金账号", _userId),
            Row("AppID", _appId),
            Row("交易前置", _tdFront),
            Row("行情前置", _mdFront),
            Row("密码", _password),
            Row("Auth Code", _authCode),
        });
        _tqSection = Section("TQ 账户", new Control[]
        {
            Row("经纪商名称", _tqBrokerName),
            Row("登录账号", _tqUserId),
            Row("Broker ID", _tqBrokerId),
            Row("交易前置（可空）", _tqTdFront),
            Row("账户密码", _tqPassword),
            Row("TQ 用户名", _tqAuthUser),
            Row("TQ 密码", _tqAuthPassword),
            Row("TQ Auth URL", _tqAuthUrl),
        });
        _tqAuthUrl.Text = "https://auth.shinnytech.com";
        _type.SelectionChanged += (_, _) => ApplyTypeVisibility();

        var localAuthRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _localAuthCode, _clearLocalAuth },
        };
        var basic = Section("账户信息", new Control[]
        {
            Row("账户 ID（不可改）", _id),
            Row("显示名称", _label),
            Row("分组", _group),
            Row("账户类型", _type),
            Row("本地敏感操作授权码", localAuthRow),
            Row("", _enabled),
            Row("", _allowTransfer),
        });
        var form = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                basic,
                _ctpSection,
                _tqSection,
                _status,
            },
        };

        var left = new DockPanel { Margin = new Thickness(0, 0, 10, 0) };
        var leftHeader = new TextBlock
        {
            Text = "本地账户",
            FontSize = UiTokens.Fonts.Section,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Text,
            Margin = new Thickness(0, 0, 0, 8),
        };
        DockPanel.SetDock(leftHeader, Dock.Top);
        left.Children.Add(leftHeader);
        var leftButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var newCtp = SmallButton("新增 CTP");
        newCtp.Click += (_, _) => BeginNew(AccountType.Ctp);
        var newTq = SmallButton("新增 TQ");
        newTq.Click += (_, _) => BeginNew(AccountType.Tq);
        var refresh = SmallButton("刷新");
        refresh.Click += async (_, _) => await RefreshAsync();
        leftButtons.Children.Add(newCtp);
        leftButtons.Children.Add(newTq);
        leftButtons.Children.Add(refresh);
        DockPanel.SetDock(leftButtons, Dock.Bottom);
        left.Children.Add(leftButtons);
        var listBorder = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4),
            Child = _list,
        };
        left.Children.Add(listBorder);

        var right = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
        };
        var rightScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = form,
        };
        right.Children.Add(rightScroll);
        var actions = BuildActions();
        Grid.SetRow(actions, 1);
        right.Children.Add(actions);
        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("300,*"),
            Margin = new Thickness(14),
        };
        root.Children.Add(new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10),
            Child = left,
        });
        var rightBorder = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12),
            Child = right,
        };
        Grid.SetColumn(rightBorder, 1);
        root.Children.Add(rightBorder);
        Content = root;
        Closed += (_, _) => _workspace.Changed -= OnWorkspaceChanged;
        _workspace.Changed += OnWorkspaceChanged;
        Loaded += async (_, _) =>
        {
            await RefreshAsync();
            if (_items.Count > 0) _list.SelectedIndex = 0;
            else BeginNew(AccountType.Ctp);
        };
    }

    public static Task ShowAsync(Window owner, AccountWorkspace workspace) =>
        new AccountManagerWindow(workspace).ShowDialog(owner);

    internal static AccountManagerWindow CreateForCapture(AccountWorkspace workspace) =>
        new(workspace);

    private void OnWorkspaceChanged() =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RefreshAsync());

    private async Task RefreshAsync()
    {
        try
        {
            var selected = (_list.SelectedItem as AccountListItem)?.Id;
            _items.Clear();
            foreach (var record in _workspace.LoadAccounts())
            {
                var status = _workspace.GetStatus(record.Id);
                _items.Add(new AccountListItem(
                    record.Id,
                    $"[{record.Group}] {record.Label} · {record.Type}",
                    DescribeStatus(record, status),
                    record));
            }
            if (selected is not null)
            {
                _list.SelectedItem = _items.FirstOrDefault(item => item.Id == selected);
            }
            try
            {
                await _workspace.GetNodeAccountsAsync();
            }
            catch (Exception exception)
            {
                _status.Text = "node 账户列表不可用: " + exception.Message;
            }
        }
        catch (Exception exception)
        {
            _status.Text = "账户列表加载失败: " + exception.Message;
        }
    }

    private static string DescribeStatus(AccountRecord record, AccountRuntimeStatus status)
    {
        if (!record.Enabled) return "已停用";
        var suffix = string.IsNullOrWhiteSpace(status.Error) ? "" : " · " + status.Error;
        return status.Status switch
        {
            "Ready" => "已登录 · ready" + suffix,
            "Running" => "gateway 运行中" + suffix,
            "Connecting" or "Connected" => "已接入 node，等待登录" + suffix,
            "Starting" => "启动中" + suffix,
            _ => status.Status + suffix,
        };
    }

    private void LoadSelected()
    {
        if (_list.SelectedItem is not AccountListItem item) return;
        var record = _workspace.FindAccount(item.Id) ?? item.Record;
        _editingExisting = true;
        _id.Text = record.Id;
        _id.IsReadOnly = true;
        _label.Text = record.Label;
        _group.Text = record.Group;
        _type.SelectedItem = record.Type == AccountType.Tq ? "TQ" : "CTP";
        _enabled.IsChecked = record.Enabled;
        _allowTransfer.IsChecked = record.AllowTransfer;
        _brokerId.Text = record.BrokerId;
        _brokerName.Text = record.BrokerName;
        _userId.Text = record.UserId;
        _appId.Text = record.AppId;
        _tdFront.Text = record.TdFront;
        _mdFront.Text = record.MdFront;
        _tqAuthUrl.Text = record.TqAuthUrl;
        _password.Text = "";
        _authCode.Text = "";
        _localAuthCode.Text = "";
        _clearLocalAuth.IsChecked = false;
        _tqBrokerName.Text = record.BrokerName;
        _tqUserId.Text = record.UserId;
        _tqBrokerId.Text = record.BrokerId;
        _tqTdFront.Text = record.TdFront;
        _tqPassword.Text = "";
        _tqAuthUser.Text = "";
        _tqAuthPassword.Text = "";
        _status.Text = DescribeStatus(record, _workspace.GetStatus(record.Id));
        ApplyTypeVisibility();
    }

    private void BeginNew(AccountType type)
    {
        _editingExisting = false;
        _list.SelectedItem = null;
        _id.Text = "";
        _id.IsReadOnly = false;
        _label.Text = "";
        _group.Text = "默认";
        _type.SelectedItem = type == AccountType.Tq ? "TQ" : "CTP";
        _enabled.IsChecked = true;
        _allowTransfer.IsChecked = false;
        _brokerId.Text = type == AccountType.Ctp ? "9999" : "";
        _brokerName.Text = "";
        _userId.Text = "";
        _appId.Text = type == AccountType.Ctp ? "SHINNY_TQ_1.0" : "";
        _tdFront.Text = "";
        _mdFront.Text = "";
        _tqAuthUrl.Text = "https://auth.shinnytech.com";
        _password.Text = "";
        _authCode.Text = "";
        _localAuthCode.Text = "";
        _clearLocalAuth.IsChecked = false;
        _tqBrokerName.Text = "";
        _tqUserId.Text = "";
        _tqBrokerId.Text = "";
        _tqTdFront.Text = "";
        _tqPassword.Text = "";
        _tqAuthUser.Text = "";
        _tqAuthPassword.Text = "";
        _status.Text = "填写账户后保存；密码只会在本地加密保存";
        ApplyTypeVisibility();
    }

    private void ApplyTypeVisibility()
    {
        var tq = string.Equals(_type.SelectedItem as string, "TQ", StringComparison.Ordinal);
        _ctpSection.IsVisible = !tq;
        _tqSection.IsVisible = tq;
    }

    private Control BuildActions()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var save = ActionButton("保存", async () => await SaveOnlyAsync());
        var start = ActionButton("启动 / 登录", async () => await StartOrTestAsync(test: false));
        var test = ActionButton("测试连接", async () => await StartOrTestAsync(test: true));
        var stop = ActionButton("停止 / 登出", async () => await StopAsync());
        var delete = ActionButton("删除", async () => await DeleteAsync());
        var settlement = ActionButton("结算单", async () => await OpenSettlementAsync());
        var transfer = ActionButton("银期转账", async () => await OpenTransferAsync());
        var close = new Button { Content = "关闭", Width = 76 };
        close.Click += (_, _) => Close();
        foreach (var button in new[] { save, start, test, stop, delete, settlement, transfer })
        {
            _busyButtons.Add(button);
        }
        panel.Children.Add(save);
        panel.Children.Add(start);
        panel.Children.Add(test);
        panel.Children.Add(stop);
        panel.Children.Add(delete);
        panel.Children.Add(settlement);
        panel.Children.Add(transfer);
        panel.Children.Add(close);
        return panel;
    }

    private Button ActionButton(string text, Func<Task> action)
    {
        var button = SmallButton(text);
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
                AppLog.Warn("Accounts", "account action failed", exception);
            }
        };
        return button;
    }

    private async Task SaveOnlyAsync()
    {
        var id = await SaveFormAsync();
        if (id is not null) _status.Text = $"已保存 {id}；密码已加密写入本地保险箱";
    }

    private async Task StartOrTestAsync(bool test)
    {
        var id = await SaveFormAsync();
        if (id is null) return;
        await RunBusyAsync(async () =>
        {
            _status.Text = test ? "正在启动 gateway 并等待 node ready…" : "正在启动 gateway…";
            if (test)
            {
                var status = await _workspace.TestAsync(id);
                _status.Text = $"测试通过：{status.Status}";
            }
            else
            {
                await _workspace.StartAsync(id);
                _status.Text = "gateway 已启动并注册到 node；登录状态见账户列表";
            }
            await RefreshAsync();
        });
    }

    private async Task StopAsync()
    {
        var id = CurrentId();
        if (id is null) return;
        await RunBusyAsync(async () =>
        {
            await _workspace.StopAsync(id);
            _status.Text = "已停止并从 node 注销";
            await RefreshAsync();
        });
    }

    private async Task OpenSettlementAsync()
    {
        var id = CurrentId();
        if (id is null) return;
        var record = _workspace.FindAccount(id);
        if (record is null) return;
        await SettlementWindow.ShowAsync(this, _workspace, record);
    }

    private async Task OpenTransferAsync()
    {
        var id = CurrentId();
        if (id is null) return;
        var record = _workspace.FindAccount(id);
        if (record is null) return;
        if (record.Type != AccountType.Ctp)
        {
            _status.Text = "银期转账只支持 CTP 期货账户";
            return;
        }
        await TransferWindow.ShowAsync(this, _workspace, record);
    }

    private async Task DeleteAsync()
    {
        var id = CurrentId();
        if (id is null) return;
        var confirmed = await ConfirmWindow.ShowAsync(
            this,
            "删除本地账户",
            $"确定删除 {id}？会停止 gateway、从 node 注销并清除本地加密凭据。此操作不可撤销。");
        if (!confirmed) return;
        await RunBusyAsync(async () =>
        {
            await _workspace.DeleteAsync(id);
            BeginNew(AccountType.Ctp);
            await RefreshAsync();
            _status.Text = "账户已删除";
        });
    }

    private async Task<string?> SaveFormAsync()
    {
        try
        {
            var id = AccountVault.NormalizeId(_id.Text);
            var tq = string.Equals(_type.SelectedItem as string, "TQ", StringComparison.Ordinal);
            var input = new AccountInput
            {
                Id = id,
                Label = _label.Text ?? "",
                Group = _group.Text ?? "默认",
                Type = tq ? AccountType.Tq : AccountType.Ctp,
                Enabled = _enabled.IsChecked == true,
                AllowTransfer = _allowTransfer.IsChecked == true,
                BrokerId = tq ? (_tqBrokerId.Text ?? "") : (_brokerId.Text ?? ""),
                BrokerName = tq ? (_tqBrokerName.Text ?? "") : (_brokerName.Text ?? ""),
                UserId = tq ? (_tqUserId.Text ?? "") : (_userId.Text ?? ""),
                AppId = tq ? "" : (_appId.Text ?? ""),
                TdFront = tq ? (_tqTdFront.Text ?? "") : (_tdFront.Text ?? ""),
                MdFront = tq ? "" : (_mdFront.Text ?? ""),
                TqAuthUrl = _tqAuthUrl.Text ?? "",
                Password = tq ? (_tqPassword.Text ?? "") : (_password.Text ?? ""),
                AuthCode = tq ? "" : (_authCode.Text ?? ""),
                TqAuthUserName = tq ? (_tqAuthUser.Text ?? "") : "",
                TqAuthPassword = tq ? (_tqAuthPassword.Text ?? "") : "",
                LocalAuthCode = _localAuthCode.Text ?? "",
                ClearAuthorizationCode = _clearLocalAuth.IsChecked == true,
            };
            _workspace.SaveAccount(input);
            _localAuthCode.Text = "";
            _clearLocalAuth.IsChecked = false;
            _editingExisting = true;
            _id.IsReadOnly = true;
            await RefreshAsync();
            _list.SelectedItem = _items.FirstOrDefault(item => item.Id == id);
            return id;
        }
        catch (Exception exception)
        {
            _status.Text = "保存失败: " + exception.Message;
            return null;
        }
    }

    private string? CurrentId()
    {
        if (_editingExisting)
        {
            try
            {
                return AccountVault.NormalizeId(_id.Text);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        foreach (var button in _busyButtons) button.IsEnabled = false;
        try
        {
            await action();
        }
        finally
        {
            _busy = false;
            foreach (var button in _busyButtons) button.IsEnabled = true;
        }
    }

    private static TextBox Field() => new()
    {
        MinWidth = 300,
        Height = 30,
        FontSize = UiTokens.Fonts.Body,
    };

    private static TextBox SecretField(string watermark) => new()
    {
        MinWidth = 300,
        Height = 30,
        FontSize = UiTokens.Fonts.Body,
        PasswordChar = '●',
        PlaceholderText = watermark,
    };

    private static Button SmallButton(string text) => new()
    {
        Content = text,
        Height = 28,
        Padding = new Thickness(10, 0),
        FontSize = UiTokens.Fonts.Label,
    };

    private static Border Section(string title, IReadOnlyList<Control> rows)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Gold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        foreach (var row in rows) panel.Children.Add(row);
        return new Border
        {
            Background = AppTheme.PanelAlt,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(10),
            Child = panel,
        };
    }

    private static Control Row(string label, Control editor)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("130,*"),
            Margin = new Thickness(0, 1),
        };
        var text = new TextBlock
        {
            Text = label,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(text);
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return grid;
    }
}
