using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TqSdk.Accounts;
using TqSdk.Contracts;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>
/// CTP 结算单：按交易日查询/确认、归档到本地、复制/导出文本。
/// 只展示 CTP 柜台返回的监管结算数据，不抓取监控中心网页。
/// </summary>
internal sealed class SettlementWindow : Window
{
    private readonly AccountWorkspace _workspace;
    private readonly AccountRecord _account;
    private readonly TextBox _tradingDay = new()
    {
        Text = DateTime.Now.ToString("yyyyMMdd"),
        Width = 120,
        Height = 28,
    };
    private readonly ComboBox _archivePicker = new()
    {
        Width = 120,
        Height = 28,
        PlaceholderText = "本地归档",
    };
    private readonly TextBox _content = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        FontFamily = new FontFamily("monospace"),
        FontSize = UiTokens.Fonts.Caption,
        MinHeight = 360,
    };
    private readonly TextBlock _status = new()
    {
        Foreground = AppTheme.Muted,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 36,
    };
    private readonly TextBlock _confirmStatus = new()
    {
        Foreground = AppTheme.Gold,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly List<Button> _buttons = [];
    private SettlementDto? _settlement;
    private bool _busy;
    private bool _refreshingArchive;

    private SettlementWindow(AccountWorkspace workspace, AccountRecord account)
    {
        _workspace = workspace;
        _account = account;
        Title = "结算单 · " + account.Label;
        Width = 980;
        Height = 720;
        MinWidth = 760;
        MinHeight = 520;
        Background = AppTheme.Background;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var title = new TextBlock
        {
            Text = $"{account.Label} · {account.Id}",
            FontSize = UiTokens.Fonts.Section,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Text,
        };
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        toolbar.Children.Add(new TextBlock
        {
            Text = "交易日",
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });
        toolbar.Children.Add(_tradingDay);
        toolbar.Children.Add(ActionButton("查询结算单", QueryAsync));
        toolbar.Children.Add(ActionButton("确认状态", ConfirmStatusAsync));
        toolbar.Children.Add(ActionButton("确认结算单", ConfirmAsync));
        toolbar.Children.Add(ActionButton("复制全文", CopyAsync));
        toolbar.Children.Add(ActionButton("导出文本", ExportAsync));
        toolbar.Children.Add(ActionButton("导出 PDF", ExportPdfAsync));
        toolbar.Children.Add(_archivePicker);
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            Margin = new Thickness(14),
        };
        root.Children.Add(title);
        var topBar = new Grid { Margin = new Thickness(0, 10, 0, 8) };
        topBar.Children.Add(toolbar);
        Grid.SetRow(topBar, 1);
        root.Children.Add(topBar);
        var contentBorder = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = _content,
            },
        };
        Grid.SetRow(contentBorder, 2);
        root.Children.Add(contentBorder);
        var bottom = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { _confirmStatus, _status },
        };
        Grid.SetRow(bottom, 3);
        root.Children.Add(bottom);
        Content = root;
        _archivePicker.SelectionChanged += async (_, _) =>
        {
            if (_refreshingArchive || _archivePicker.SelectedItem is not string day) return;
            _tradingDay.Text = day;
            await LoadArchiveAsync(day);
        };
        Loaded += async (_, _) =>
        {
            RefreshArchiveDays();
            await ConfirmStatusAsync();
            await QueryAsync();
        };
    }

    public static Task ShowAsync(Window owner, AccountWorkspace workspace, AccountRecord account) =>
        new SettlementWindow(workspace, account).ShowDialog(owner);

    public static Task ShowAsync(
        Window owner,
        AccountWorkspace workspace,
        string accountId,
        string label) =>
        new SettlementWindow(
            workspace,
            new AccountRecord { Id = accountId, Label = label }).ShowDialog(owner);

    internal static SettlementWindow CreateForCapture(
        AccountWorkspace workspace,
        string accountId,
        string label) =>
        new(workspace, new AccountRecord { Id = accountId, Label = label });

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
                AppLog.Warn("Settlement", "settlement action failed", exception);
            }
        };
        _buttons.Add(button);
        return button;
    }

    private string TradingDay => (_tradingDay.Text ?? "").Trim();

    private async Task QueryAsync()
    {
        if (TradingDay.Length == 0)
        {
            _status.Text = "请输入交易日（yyyyMMdd）";
            return;
        }
        await RunBusyAsync(async () =>
        {
            _status.Text = "查询结算单…";
            _settlement = await _workspace.Node.GetSettlementAsync(_account.Id, TradingDay);
            _content.Text = string.IsNullOrWhiteSpace(_settlement.Content)
                ? "CTP 未返回结算单正文"
                : _settlement.Content;
            _confirmStatus.Text =
                $"结算日期 {_settlement.TradingDay} · 结算编号 {_settlement.SettlementId} · "
                + $"经纪商 {_settlement.BrokerId} · 币种 {_settlement.Currency}";
            var archive = await ArchiveAsync(_settlement);
            RefreshArchiveDays();
            _status.Text = archive is null
                ? "查询成功"
                : $"查询成功 · 已归档 {archive}";
        });
    }

    private async Task ConfirmStatusAsync()
    {
        await RunBusyAsync(async () =>
        {
            _status.Text = "查询结算确认状态…";
            var status = await _workspace.Node.GetSettlementConfirmStatusAsync(
                _account.Id, TradingDay);
            _confirmStatus.Text =
                $"确认日期 {status.ConfirmDate} · 确认时间 {status.ConfirmTime} · "
                + $"结算编号 {status.SettlementId} · 投资者 {status.InvestorId}";
            _status.Text = string.IsNullOrWhiteSpace(status.ConfirmDate)
                ? "尚未确认当前结算单"
                : "结算单已确认";
        });
    }

    private async Task ConfirmAsync()
    {
        var confirmed = await ConfirmWindow.ShowAsync(
            this,
            "确认结算单",
            $"确认 {_account.Label} 在交易日 {TradingDay} 的结算单？"
            + "确认后 CTP 将视为投资者已阅。",
            "确认");
        if (!confirmed) return;
        if (!await AuthorizationWindow.ShowAsync(
                this, _workspace, _account.Id, "确认结算单"))
        {
            return;
        }
        await RunBusyAsync(async () =>
        {
            _status.Text = "提交结算确认…";
            var status = await _workspace.Node.ConfirmSettlementAsync(_account.Id, TradingDay);
            _confirmStatus.Text =
                $"确认日期 {status.ConfirmDate} · 确认时间 {status.ConfirmTime} · "
                + $"结算编号 {status.SettlementId}";
            _status.Text = "结算单已确认";
        });
    }

    private async Task CopyAsync()
    {
        var text = _content.Text ?? "";
        if (text.Length == 0) return;
        if (Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
            _status.Text = "结算单全文已复制";
        }
    }

    private async Task ExportPdfAsync()
    {
        var text = _content.Text ?? "";
        if (text.Length == 0) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出结算单 PDF",
            SuggestedFileName = $"settlement-{_account.Id}-{TradingDay}.pdf",
            DefaultExtension = "pdf",
            FileTypeChoices =
            [
                new FilePickerFileType("PDF 文件") { Patterns = ["*.pdf"] },
            ],
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            _status.Text = "当前存储提供程序不返回本地路径，无法生成 PDF";
            return;
        }
        SettlementArchive.ExportPdf(
            path,
            $"CTP 结算单 · {_account.Label} · {TradingDay}",
            text);
        _status.Text = "结算单 PDF 已导出";
    }

    private async Task ExportAsync()
    {
        var text = _content.Text ?? "";
        if (text.Length == 0) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出结算单",
            SuggestedFileName = $"settlement-{_account.Id}-{TradingDay}.txt",
            DefaultExtension = "txt",
            FileTypeChoices =
            [
                new FilePickerFileType("文本文件") { Patterns = ["*.txt"] },
            ],
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(text);
        _status.Text = "结算单已导出";
    }

    private Task<string?> ArchiveAsync(SettlementDto settlement) =>
        Task.FromResult(SettlementArchive.Write(_account.Id, settlement, TradingDay));

    private void RefreshArchiveDays()
    {
        _refreshingArchive = true;
        try
        {
            var days = SettlementArchive.ListDays(_account.Id);
            var selected = _archivePicker.SelectedItem as string;
            _archivePicker.ItemsSource = days;
            if (selected is not null && days.Contains(selected, StringComparer.Ordinal))
            {
                _archivePicker.SelectedItem = selected;
            }
            else if (days.Count > 0 && days[0] == TradingDay)
            {
                _archivePicker.SelectedItem = days[0];
            }
        }
        finally
        {
            _refreshingArchive = false;
        }
    }

    private async Task LoadArchiveAsync(string day)
    {
        var text = SettlementArchive.Read(_account.Id, day);
        if (text is null)
        {
            _status.Text = $"未找到 {day} 的本地归档";
            return;
        }
        _content.Text = text;
        _confirmStatus.Text = $"本地归档 · {day}";
        _status.Text = "已加载本地归档";
        await Task.CompletedTask;
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        foreach (var button in _buttons) button.IsEnabled = false;
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            _status.Text = exception.Message;
            AppLog.Warn("Settlement", "settlement request failed", exception);
        }
        finally
        {
            _busy = false;
            foreach (var button in _buttons) button.IsEnabled = true;
        }
    }
}
