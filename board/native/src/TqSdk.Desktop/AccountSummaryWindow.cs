using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TqSdk.Accounts;
using TqSdk.Contracts;
using TqSdk.Table;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record SummaryAccountRow(
    string AccountId,
    string Label,
    string Group,
    string Type,
    string Status,
    double? Balance,
    double? Available,
    double? Margin,
    double? FloatProfit,
    double? Commission);

internal sealed record SummaryPositionRow(
    string AccountId,
    string AccountLabel,
    string InstrumentId,
    long VolumeLong,
    long VolumeShort,
    long Net,
    double? LastPrice,
    double? FloatProfit,
    double? Margin);

/// <summary>
/// 多账户汇总：总权益/可用/保证金/浮盈/手续费，持仓支持“逐账户”和“净敞口”
/// 两种展示。净敞口只改变展示，不合并账户持仓，也不影响风控。
/// </summary>
internal sealed class AccountSummaryWindow : Window
{
    private readonly AccountWorkspace _workspace;
    private readonly TextBlock _totals = new()
    {
        Foreground = AppTheme.Text,
        FontSize = UiTokens.Fonts.Label,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TextBlock _modeHint = new()
    {
        Foreground = AppTheme.Muted,
        FontSize = UiTokens.Fonts.Caption,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _status = new()
    {
        Foreground = AppTheme.Muted,
        FontSize = UiTokens.Fonts.Caption,
    };
    private readonly Button _perAccount = new()
    {
        Content = "逐账户",
        Height = 26,
        Padding = new Thickness(10, 0),
        FontSize = UiTokens.Fonts.Label,
    };
    private readonly Button _netExposure = new()
    {
        Content = "净敞口",
        Height = 26,
        Padding = new Thickness(10, 0),
        FontSize = UiTokens.Fonts.Label,
    };
    private readonly ComboBox _groupFilter = new()
    {
        Width = 150,
        Height = 26,
        FontSize = UiTokens.Fonts.Label,
    };
    private readonly TradingTableView<SummaryAccountRow> _accountsTable;
    private readonly TradingTableView<SummaryPositionRow> _positionsTable;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _netMode;
    private bool _refreshing;
    private bool _updatingGroups;
    private string? _selectedGroup;
    private string[] _groupItems = ["全部分组"];

    private AccountSummaryWindow(AccountWorkspace workspace)
    {
        _workspace = workspace;
        Title = "账户汇总";
        Width = 1180;
        Height = 760;
        MinWidth = 900;
        MinHeight = 560;
        Background = AppTheme.Background;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _accountsTable = new TradingTableView<SummaryAccountRow>(
            "account-summary-accounts",
            new TableColumn<SummaryAccountRow>[]
            {
                new() { Key = "account", Header = "账户", Width = 100, Value = row => row.AccountId },
                new() { Key = "label", Header = "名称", Width = 140, Value = row => row.Label },
                new() { Key = "group", Header = "分组", Width = 90, Value = row => row.Group },
                new() { Key = "type", Header = "类型", Width = 70, Value = row => row.Type },
                new() { Key = "status", Header = "状态", Width = 110, Value = row => row.Status },
                new()
                {
                    Key = "balance",
                    Header = "权益",
                    Width = 110,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Balance ?? double.NaN,
                    Format = "N2",
                },
                new()
                {
                    Key = "available",
                    Header = "可用",
                    Width = 110,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Available ?? double.NaN,
                    Format = "N2",
                },
                new()
                {
                    Key = "margin",
                    Header = "保证金",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Margin ?? double.NaN,
                    Format = "N2",
                },
                new()
                {
                    Key = "float",
                    Header = "浮盈",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.FloatProfit ?? double.NaN,
                    Format = "N2",
                    Foreground = row => row.FloatProfit switch
                    {
                        > 0 => AppTheme.Up,
                        < 0 => AppTheme.Down,
                        _ => AppTheme.Muted,
                    },
                },
                new()
                {
                    Key = "commission",
                    Header = "手续费",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Commission ?? double.NaN,
                    Format = "N2",
                },
            },
            rowKey: row => row.AccountId,
            theme: AppTheme.TableTheme);
        _accountsTable.SetEmptyText("暂无账户；先在“账户管理”中添加并启动账户");

        _positionsTable = new TradingTableView<SummaryPositionRow>(
            "account-summary-positions",
            new TableColumn<SummaryPositionRow>[]
            {
                new() { Key = "account", Header = "账户", Width = 130, Value = row => row.AccountLabel },
                new() { Key = "symbol", Header = "合约", Width = 130, Value = row => row.InstrumentId },
                new()
                {
                    Key = "long",
                    Header = "多",
                    Width = 80,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.VolumeLong,
                    Format = "N0",
                },
                new()
                {
                    Key = "short",
                    Header = "空",
                    Width = 80,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.VolumeShort,
                    Format = "N0",
                },
                new()
                {
                    Key = "net",
                    Header = "净",
                    Width = 80,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Net,
                    Format = "N0",
                    Foreground = row => row.Net switch
                    {
                        > 0 => AppTheme.Up,
                        < 0 => AppTheme.Down,
                        _ => AppTheme.Muted,
                    },
                },
                new()
                {
                    Key = "last",
                    Header = "最新",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.LastPrice ?? double.NaN,
                    Format = "F2",
                },
                new()
                {
                    Key = "float",
                    Header = "浮盈",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.FloatProfit ?? double.NaN,
                    Format = "N2",
                    Foreground = row => row.FloatProfit switch
                    {
                        > 0 => AppTheme.Up,
                        < 0 => AppTheme.Down,
                        _ => AppTheme.Muted,
                    },
                },
                new()
                {
                    Key = "margin",
                    Header = "保证金",
                    Width = 100,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Margin ?? double.NaN,
                    Format = "N2",
                },
            },
            rowKey: row => row.AccountId + "|" + row.InstrumentId,
            theme: AppTheme.TableTheme);
        _positionsTable.SetEmptyText("暂无持仓");

        var header = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "多账户汇总",
                            Foreground = AppTheme.Text,
                            FontSize = UiTokens.Fonts.Section,
                            FontWeight = FontWeight.SemiBold,
                        },
                        _modeHint,
                    },
                },
                _totals,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        _perAccount,
                        _netExposure,
                        new TextBlock
                        {
                            Text = "分组",
                            Foreground = AppTheme.Muted,
                            FontSize = UiTokens.Fonts.Caption,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(12, 0, 0, 0),
                        },
                        _groupFilter,
                    },
                },
            },
        };
        _perAccount.Click += (_, _) => SetMode(net: false);
        _netExposure.Click += (_, _) => SetMode(net: true);
        _groupFilter.SelectionChanged += async (_, _) =>
        {
            if (_updatingGroups) return;
            var selected = _groupFilter.SelectedItem as string;
            _selectedGroup = string.IsNullOrWhiteSpace(selected) || selected == "全部分组"
                ? null
                : selected;
            await RefreshAsync();
        };
        var refresh = new Button { Content = "刷新", Height = 26, Padding = new Thickness(10, 0) };
        refresh.Click += async (_, _) => await RefreshAsync();
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        toolbar.Children.Add(_status);
        Grid.SetColumn(refresh, 1);
        toolbar.Children.Add(refresh);

        var accountHeader = new TextBlock
        {
            Text = "账户权益",
            Foreground = AppTheme.Gold,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 2, 0, 2),
        };
        var positionHeader = new TextBlock
        {
            Text = "持仓",
            Foreground = AppTheme.Gold,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 6, 0, 2),
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,*"),
            Margin = new Thickness(12),
        };
        root.Children.Add(header);
        Grid.SetRow(accountHeader, 1);
        root.Children.Add(accountHeader);
        Grid.SetRow(_accountsTable, 2);
        root.Children.Add(_accountsTable);
        var positionLine = new DockPanel { Margin = new Thickness(0) };
        positionLine.Children.Add(positionHeader);
        positionLine.Children.Add(toolbar);
        Grid.SetRow(positionLine, 3);
        root.Children.Add(positionLine);
        Grid.SetRow(_positionsTable, 4);
        root.Children.Add(_positionsTable);
        Content = root;

        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            SetMode(net: false, refresh: false);
            await RefreshAsync();
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    public static Task ShowAsync(Window owner, AccountWorkspace workspace) =>
        new AccountSummaryWindow(workspace).ShowDialog(owner);

    internal static AccountSummaryWindow CreateForCapture(AccountWorkspace workspace) =>
        new(workspace);

    private void SetMode(bool net, bool refresh = true)
    {
        _netMode = net;
        _perAccount.Classes.Set("active", !net);
        _netExposure.Classes.Set("active", net);
        _modeHint.Text = net
            ? "净敞口只做跨账户净额展示，不改变各账户持仓或风控"
            : "默认逐账户展示，不跨账户抵消";
        if (refresh) _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var portfolio = await _workspace.GetPortfolioAsync();
            var nodeAccounts = await _workspace.GetNodeAccountsAsync();
            var vault = _workspace.LoadAccounts()
                .ToDictionary(record => record.Id, StringComparer.Ordinal);
            var groupNames = vault.Values
                .Select(record => string.IsNullOrWhiteSpace(record.Group) ? "默认" : record.Group)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            var groupItems = new[] { "全部分组" }.Concat(groupNames).ToArray();
            if (!groupItems.SequenceEqual(_groupItems))
            {
                _groupItems = groupItems;
                _updatingGroups = true;
                var current = _groupFilter.SelectedItem as string ?? "全部分组";
                _groupFilter.ItemsSource = groupItems;
                _groupFilter.SelectedItem = groupItems.Contains(current)
                    ? current
                    : "全部分组";
                _updatingGroups = false;
            }
            if (_selectedGroup is not null && !groupNames.Contains(_selectedGroup))
            {
                _selectedGroup = null;
                _updatingGroups = true;
                _groupFilter.SelectedItem = "全部分组";
                _updatingGroups = false;
            }
            var allAccountRows = new List<SummaryAccountRow>();
            var ids = vault.Keys
                .Concat(portfolio.Accounts.Keys)
                .Concat(nodeAccounts.Accounts.Select(item => item.AccountId))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var record = vault.GetValueOrDefault(id);
                var account = portfolio.Accounts.GetValueOrDefault(id);
                var info = nodeAccounts.Accounts.FirstOrDefault(
                    item => string.Equals(item.AccountId, id, StringComparison.Ordinal));
                var runtime = _workspace.GetStatus(id);
                var label = record?.Label
                            ?? (string.IsNullOrWhiteSpace(account?.Label) ? id : account!.Label);
                var status = runtime.Status;
                if (info is { Ready: true }) status = "Ready";
                else if (info is not null) status = "等待登录";
                var snapshot = account?.Account;
                var group = string.IsNullOrWhiteSpace(record?.Group) ? "默认" : record!.Group;
                allAccountRows.Add(new SummaryAccountRow(
                    id,
                    label,
                    group,
                    (record?.Type ?? AccountType.Ctp).ToString().ToUpperInvariant(),
                    status,
                    snapshot?.Balance,
                    snapshot?.Available,
                    snapshot?.Margin,
                    snapshot?.FloatProfit,
                    snapshot?.Commission));
            }
            var accountRows = _selectedGroup is null
                ? allAccountRows
                : allAccountRows
                    .Where(row => string.Equals(row.Group, _selectedGroup, StringComparison.Ordinal))
                    .ToList();
            _accountsTable.SetRows(accountRows);

            HashSet<string>? allowedAccounts = _selectedGroup is null
                ? null
                : accountRows.Select(row => row.AccountId).ToHashSet(StringComparer.Ordinal);
            var positions = _netMode
                ? AccountSummaryMath.BuildNetPositions(
                    portfolio,
                    allowedAccounts,
                    _selectedGroup is null
                        ? "全部账户 · 净敞口"
                        : $"分组 {_selectedGroup} · 净敞口")
                : BuildPerAccountPositions(portfolio);
            if (!_netMode && allowedAccounts is not null)
            {
                positions = positions
                    .Where(row => allowedAccounts.Contains(row.AccountId))
                    .ToList();
            }
            _positionsTable.SetRows(positions);

            var totals = portfolio.Totals;
            var balance = _selectedGroup is null
                ? totals.Balance
                : Sum(accountRows.Select(row => row.Balance));
            var available = _selectedGroup is null
                ? totals.Available
                : Sum(accountRows.Select(row => row.Available));
            var margin = _selectedGroup is null
                ? totals.Margin
                : Sum(accountRows.Select(row => row.Margin));
            var floatProfit = _selectedGroup is null
                ? totals.FloatProfit
                : Sum(accountRows.Select(row => row.FloatProfit));
            var commission = _selectedGroup is null
                ? totals.Commission
                : Sum(accountRows.Select(row => row.Commission));
            _totals.Text =
                $"总权益 {FormatMoney(balance)} · 可用 {FormatMoney(available)} · "
                + $"保证金 {FormatMoney(margin)} · 浮盈 {FormatMoney(floatProfit)} · "
                + $"手续费 {FormatMoney(commission)}";
            _status.Text =
                $"{accountRows.Count} 个账户 · {positions.Count} 条持仓 · "
                + $"分组 {_selectedGroup ?? "全部"} · {DateTime.Now:HH:mm:ss} 更新";
        }
        catch (Exception exception)
        {
            _status.Text = "汇总刷新失败: " + exception.Message;
            AppLog.Warn("Accounts", "summary refresh failed", exception);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private static List<SummaryPositionRow> BuildPerAccountPositions(PortfolioResponseDto portfolio)
    {
        var rows = new List<SummaryPositionRow>();
        foreach (var (accountId, account) in portfolio.Accounts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var label = string.IsNullOrWhiteSpace(account.Label) ? accountId : account.Label;
            foreach (var position in account.Positions)
            {
                var longVolume = position.VolumeLong ?? 0;
                var shortVolume = position.VolumeShort ?? 0;
                rows.Add(new SummaryPositionRow(
                    accountId,
                    label,
                    position.InstrumentId,
                    longVolume,
                    shortVolume,
                    longVolume - shortVolume,
                    position.LastPrice,
                    position.FloatProfit,
                    position.Margin));
            }
        }
        return rows;
    }

    private static double? Sum(IEnumerable<double?> values)
    {
        var seen = false;
        var total = 0.0;
        foreach (var value in values)
        {
            if (value is null || !double.IsFinite(value.Value)) continue;
            total += value.Value;
            seen = true;
        }
        return seen ? total : null;
    }

    private static string FormatMoney(double? value) =>
        value is { } number && double.IsFinite(number) ? number.ToString("N2") : "--";
}
