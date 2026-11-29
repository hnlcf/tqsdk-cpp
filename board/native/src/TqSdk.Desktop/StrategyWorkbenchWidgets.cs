using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Chart.Core;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed class StrategyListWidget : UserControl
{
    private readonly StrategyWorkbenchState _state;
    private readonly ListBox _list = new();
    private readonly StackPanel _details = new() { Spacing = 5 };
    private readonly TextBlock _status = new() { Text = "策略未加载", Foreground = AppTheme.Muted };
    private bool _refreshing;
    private string? _detailsDescriptorId;
    private string _detailsAccounts = "";
    private Button? _startButton;
    private Button? _stopButton;

    public StrategyListWidget(StrategyWorkbenchState state)
    {
        _state = state;
        var root = new DockPanel { LastChildFill = true };
        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 5),
            Background = AppTheme.Surface,
        };
        var refresh = Button("刷新");
        refresh.Click += async (_, _) => await RefreshAsync();
        var manager = Button("插件管理");
        manager.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window window)
            {
                await PluginManagerWindow.ShowAsync(window);
            }
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
        };
        actions.Children.Add(refresh);
        actions.Children.Add(manager);
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);
        header.Children.Add(_status);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var detailsHost = new Border
        {
            [DockPanel.DockProperty] = Dock.Bottom,
            Height = 260,
            Margin = new Thickness(0, 6, 0, 0),
            Background = AppTheme.Panel,
            Padding = new Thickness(8),
        };
        detailsHost.Child = new ScrollViewer
        {
            Content = _details,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        root.Children.Add(detailsHost);
        _list.Background = AppTheme.Panel;
        _list.BorderBrush = AppTheme.Border;
        _list.SelectionChanged += (_, _) => OnSelectionChanged();
        root.Children.Add(_list);
        Content = root;
        Loaded += async (_, _) =>
        {
            _state.Changed += OnStateChanged;
            Rebuild();
            await RefreshAsync();
        };
        Unloaded += (_, _) => _state.Changed -= OnStateChanged;
    }

    private void OnStateChanged()
    {
        if (!_refreshing) Rebuild();
    }

    private void Rebuild()
    {
        _refreshing = true;
        try
        {
            var descriptors = _state.Controller.Descriptors;
            var selectedId = _state.SelectedDescriptorId;
            _list.Items.Clear();
            foreach (var descriptor in descriptors)
            {
                _list.Items.Add(new ListBoxItem
                {
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock
                            {
                                Text = $"{descriptor.Name}  {descriptor.Version}",
                                Foreground = AppTheme.Text,
                            },
                            new TextBlock
                            {
                                Text = descriptor.Id,
                                Foreground = AppTheme.Muted,
                                FontSize = UiTokens.Fonts.Micro,
                            },
                        },
                    },
                    Tag = descriptor,
                });
            }
            var selectedIndex = descriptors
                .Select((descriptor, index) => (descriptor, index))
                .FirstOrDefault(item => item.descriptor.Id == selectedId)
                .index;
            if (descriptors.Count > 0)
            {
                _list.SelectedIndex = Math.Clamp(selectedIndex, 0, descriptors.Count - 1);
                _state.SelectDescriptor(descriptors[_list.SelectedIndex].Id);
            }
            var current = _state.SelectedDescriptor;
            var accountSignature = string.Join('|', _state.Accounts);
            if (current?.Id != _detailsDescriptorId || accountSignature != _detailsAccounts)
            {
                _detailsDescriptorId = current?.Id;
                _detailsAccounts = accountSignature;
                _details.Children.Clear();
                if (current is not null) BuildDetails(current);
            }
            UpdateStatus();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void BuildDetails(StrategyDescriptor descriptor)
    {
        _details.Children.Add(new TextBlock
        {
            Text = $"{descriptor.Name}（{descriptor.Id}）",
            Foreground = AppTheme.Text,
            FontWeight = AppTheme.UiFontWeight,
            TextWrapping = TextWrapping.Wrap,
        });
        _details.Children.Add(new TextBlock
        {
            Text = "回测合约（可输入主连/指数）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        var contractBox = new AutoCompleteBox
        {
            Text = _state.ContractFor(descriptor),
            ItemsSource = _state.ContractSuggestions(descriptor),
            Height = 26,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
            BorderBrush = AppTheme.Border,
            FilterMode = AutoCompleteFilterMode.Contains,
            MinimumPrefixLength = 0,
        };
        contractBox.LostFocus += (_, _) =>
        {
            _state.SetContract(descriptor.Id, contractBox.Text);
        };
        _details.Children.Add(contractBox);
        var parameters = _state.ParametersFor(descriptor);
        foreach (var parameter in descriptor.Parameters)
        {
            var value = parameters.GetValueOrDefault(parameter.Id, parameter.Default);
            var box = new TextBox
            {
                Text = value.ToString("G"),
                Width = 92,
                Background = AppTheme.Input,
                Foreground = AppTheme.Text,
                BorderBrush = AppTheme.Border,
            };
            box.LostFocus += (_, _) =>
            {
                if (double.TryParse(box.Text, out var parsed))
                {
                    _state.SetParameter(descriptor.Id, parameter.Id, parsed);
                }
            };
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            };
            var label = new TextBlock
            {
                Text = parameter.Label,
                Foreground = AppTheme.Muted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(label, 0);
            row.Children.Add(label);
            Grid.SetColumn(box, 1);
            box.HorizontalAlignment = HorizontalAlignment.Right;
            row.Children.Add(box);
            _details.Children.Add(row);
        }
        var period = new ComboBox
        {
            ItemsSource = StrategyWorkbenchState.Periods.Select(item => item.Label).ToArray(),
            SelectedIndex = _state.SelectedPeriodIndex,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
        };
        period.SelectionChanged += (_, _) =>
        {
            var index = Math.Clamp(period.SelectedIndex, 0, StrategyWorkbenchState.Periods.Length - 1);
            _state.SelectedPeriodNs = StrategyWorkbenchState.Periods[index].DurationNs;
        };
        _details.Children.Add(new TextBlock
        {
            Text = "运行周期（新建/重启策略生效）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _details.Children.Add(period);
        var execution = _state.ExecutionFor(descriptor);
        _details.Children.Add(new TextBlock
        {
            Text = "执行模式（非影子模式会经 node 真正报单）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        var mode = new ComboBox
        {
            ItemsSource = new[] { "影子模拟（不下单）", "模拟账户", "实盘账户" },
            SelectedIndex = (int)execution.Mode,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
        };
        _details.Children.Add(mode);
        var accounts = _state.Accounts;
        var account = new ComboBox
        {
            ItemsSource = accounts,
            SelectedItem = accounts.Contains(execution.AccountId ?? "")
                ? execution.AccountId
                : _state.DefaultAccountId,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
            IsEnabled = execution.Mode != StrategyExecutionMode.Shadow,
        };
        _details.Children.Add(new TextBlock
        {
            Text = "执行账户（必须已连接 node）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _details.Children.Add(account);
        var maxPosition = new TextBox
        {
            Text = execution.MaxPosition.ToString(),
            Width = 92,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
            BorderBrush = AppTheme.Border,
        };
        var allowShort = new CheckBox
        {
            Content = "允许空头",
            IsChecked = execution.AllowShort,
            Foreground = AppTheme.Text,
        };
        var riskRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "最大净持仓",
                    Foreground = AppTheme.Muted,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                maxPosition,
                allowShort,
            },
        };
        _details.Children.Add(riskRow);
        Button? start = null;
        void SaveExecution()
        {
            var parsedMax = int.TryParse(maxPosition.Text, out var value)
                ? Math.Clamp(value, 1, 10_000)
                : 1;
            _state.SetExecution(
                descriptor.Id,
                execution with
                {
                    Mode = (StrategyExecutionMode)Math.Clamp(mode.SelectedIndex, 0, 2),
                    AccountId = account.SelectedItem as string
                                ?? _state.DefaultAccountId,
                    MaxPosition = parsedMax,
                    AllowShort = allowShort.IsChecked == true,
                });
        }
        mode.SelectionChanged += (_, _) =>
        {
            account.IsEnabled = mode.SelectedIndex != 0;
            SaveExecution();
            UpdateStartLabel();
        };
        account.SelectionChanged += (_, _) => SaveExecution();
        maxPosition.LostFocus += (_, _) => SaveExecution();
        allowShort.IsCheckedChanged += (_, _) => SaveExecution();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        start = Button("启动");
        start.Click += async (_, _) => await StartAsync(descriptor);
        var stop = Button("停止");
        stop.Click += async (_, _) =>
        {
            await _state.Controller.StopAsync(descriptor.Id);
            _state.Notify();
        };
        _startButton = start;
        _stopButton = stop;
        void UpdateStartLabel()
        {
            if (start is null) return;
            start.Content = (StrategyExecutionMode)Math.Clamp(mode.SelectedIndex, 0, 2) switch
            {
                StrategyExecutionMode.Shadow => "启动（影子模拟）",
                StrategyExecutionMode.Sim => "启动（模拟账户）",
                _ => "启动（实盘）",
            };
        }
        UpdateStartLabel();
        buttons.Children.Add(start);
        buttons.Children.Add(stop);
        _details.Children.Add(buttons);
        var session = _state.Controller.Find(descriptor.Id);
        _details.Children.Add(new TextBlock
        {
            Text = session is null
                ? "未运行"
                : $"{session.Status}  持仓/权益 {session.Account.Equity:N2}",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
    }

    private async Task StartAsync(StrategyDescriptor descriptor)
    {
        try
        {
            var settings = _state.ExecutionFor(descriptor);
            if (settings.Mode != StrategyExecutionMode.Shadow
                && string.IsNullOrWhiteSpace(settings.AccountId))
            {
                throw new InvalidOperationException("非影子模式必须选择执行账户");
            }
            if (settings.Mode == StrategyExecutionMode.Live)
            {
                var owner = TopLevel.GetTopLevel(this) as Window;
                if (owner is null) return;
                var confirmed = await ConfirmWindow.ShowAsync(
                    owner,
                    "启动实盘策略",
                    $"策略 {descriptor.Name} 将通过账户 {settings.AccountId} 真实报单。"
                    + "确认已了解策略逻辑和风险。",
                    "启动实盘");
                if (!confirmed) return;
            }
            var parameters = _state.ParametersFor(descriptor);
            await _state.Controller.StartAsync(
                descriptor,
                parameters,
                _state.SelectedPeriodNs,
                _state.ContractFor(descriptor),
                settings);
            _state.Notify();
        }
        catch (Exception exception)
        {
            _status.Text = "启动失败: " + exception.Message;
            _status.Foreground = AppTheme.Up;
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            await _state.Controller.RefreshAsync();
            _state.Notify();
        }
        catch (Exception exception)
        {
            _status.Text = "策略 host 不可用: " + exception.Message;
            _status.Foreground = AppTheme.Up;
        }
    }

    private void OnSelectionChanged()
    {
        if (_refreshing) return;
        if (_list.SelectedItem is ListBoxItem { Tag: StrategyDescriptor descriptor })
        {
            _state.SelectDescriptor(descriptor.Id);
        }
    }

    private void UpdateStatus()
    {
        var running = _state.Controller.Sessions.Count(session => session.IsRunning);
        _status.Text = $"策略 {_state.Controller.Descriptors.Count} 个，运行中 {running} 个";
        _status.Foreground = AppTheme.Muted;
        var selectedRunning = _state.SelectedSession?.IsRunning == true;
        if (_startButton is not null) _startButton.IsEnabled = !selectedRunning;
        if (_stopButton is not null) _stopButton.IsEnabled = selectedRunning;
    }

    private static Button Button(string text) => new()
    {
        Content = text,
        Height = 26,
        Padding = new Thickness(8, 0),
        Background = AppTheme.Button,
        Foreground = AppTheme.Text,
        BorderBrush = AppTheme.Border,
    };
}

internal sealed class StrategyMonitorWidget : UserControl
{
    private readonly StrategyWorkbenchState _state;
    private readonly TextBlock _header = new() { Foreground = AppTheme.Text, FontWeight = AppTheme.UiFontWeight };
    private readonly TextBlock _stats = new() { Foreground = AppTheme.Muted };
    private readonly ListBox _logs = new();
    private readonly ListBox _intents = new();
    private readonly ListBox _fills = new();
    private readonly ListBox _executions = new();
    private readonly EquityCurveControl _equity = new();
    private string? _lastSessionId;

    public StrategyMonitorWidget(StrategyWorkbenchState state)
    {
        _state = state;
        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(6) };
        var top = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 4) };
        top.Children.Add(_header);
        top.Children.Add(_stats);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        var tabs = new TabControl { Padding = new Thickness(0) };
        tabs.Items.Add(new TabItem { Header = "日志", Content = _logs });
        tabs.Items.Add(new TabItem { Header = "意图", Content = _intents });
        tabs.Items.Add(new TabItem { Header = "成交", Content = _fills });
        tabs.Items.Add(new TabItem { Header = "委托", Content = _executions });
        tabs.Items.Add(new TabItem { Header = "权益", Content = _equity });
        root.Children.Add(tabs);
        Content = root;
        Loaded += (_, _) =>
        {
            _state.Changed += OnStateChanged;
            Refresh();
        };
        Unloaded += (_, _) => _state.Changed -= OnStateChanged;
    }

    private void OnStateChanged() => Refresh();

    private void Refresh()
    {
        var session = _state.SelectedSession;
        if (session is null)
        {
            _header.Text = _state.SelectedDescriptor is { } descriptor
                ? $"{descriptor.Name} 未启动"
                : "请选择策略";
            _stats.Text = "影子模拟：意图只在本机记账，不向 node 下单";
            _logs.Items.Clear();
            _intents.Items.Clear();
            _fills.Items.Clear();
            _executions.Items.Clear();
            _equity.SetPoints([], 0);
            return;
        }
        _header.Text = $"{session.Descriptor.Name} · {Label(session)}";
        var account = session.Account;
        _stats.Text = session.Execution.Mode == StrategyExecutionMode.Shadow
            ? $"权益 {account.Equity:N2}  已实现 {account.RealizedPnl:N2}  "
              + $"手续费 {account.Commission:N2}  回撤 {account.MaxDrawdown:P1}  "
              + $"成交 {account.Fills.Count}"
            : $"{session.Execution.Mode} account={session.Execution.AccountId}  "
              + $"净持仓 {session.ExecutionPosition(session.Symbols.FirstOrDefault() ?? "")}  "
              + $"委托 {session.ExecutionRecords.Count}  影权益 {account.Equity:N2}";
        SyncList(_logs, session.Logs.Select(line => line).ToArray());
        SyncList(
            _intents,
            session.Intents.Select(record =>
                $"{StrategyTimeText(record.TimeMs)} {record.Kind,-14} {record.Symbol,-14} "
                + $"{record.Quantity,8:F2} {(record.Executed ? "成交" : record.Note ?? "跳过")}")
                .ToArray());
        SyncList(
            _fills,
            account.Fills.Select(fill =>
                $"{StrategyTimeText(fill.TimeMs)} {(fill.IsBuy ? "买" : "卖"),-2} "
                + $"{fill.Symbol,-14} {fill.Quantity,8:F2} @ {fill.Price,10:F2} "
                + $"盈亏 {fill.RealizedPnl,10:F2} 手续费 {fill.Commission:F2}")
                .ToArray());
        SyncList(
            _executions,
            session.ExecutionRecords.Select(record =>
                $"{StrategyTimeText(record.TimeMs)} {record.Status,-10} "
                + $"{record.Side,-4} {record.Offset,-5} {record.Symbol,-14} "
                + $"{record.Quantity,4} @ {record.LimitPrice,10:F3} "
                + $"#{record.OrderId ?? "-"} {record.Error}")
                .ToArray());
        _equity.SetPoints(account.EquityCurve, account.InitialEquity);
        if (_lastSessionId != session.Descriptor.Id)
        {
            _lastSessionId = session.Descriptor.Id;
        }
    }

    private static void SyncList(ListBox list, IReadOnlyList<string> values)
    {
        if (list.Items.Count == values.Count)
        {
            var same = true;
            for (var index = 0; index < values.Count; index++)
            {
                if (!string.Equals((string?)list.Items[index], values[index], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }
        list.Items.Clear();
        foreach (var value in values) list.Items.Add(value);
        if (list.Items.Count > 0) list.ScrollIntoView(list.Items.Count - 1);
    }

    private static string Label(StrategySession session) => session.Status switch
    {
        StrategySessionStatus.Running when session.Execution.Mode == StrategyExecutionMode.Shadow =>
            "运行中（影子模拟）",
        StrategySessionStatus.Running => $"运行中（{session.Execution.Mode}）",
        StrategySessionStatus.Stopped => "已停止",
        StrategySessionStatus.Faulted => "异常",
        _ => session.Status.ToString(),
    };

    private static string StrategyTimeText(long timeMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("HH:mm:ss");
}

internal sealed class EquityCurveControl : Control
{
    private IReadOnlyList<EquityPoint> _points = [];
    private double _initial;

    public void SetPoints(IReadOnlyList<EquityPoint> points, double initialEquity)
    {
        _points = points;
        _initial = initialEquity;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        context.FillRectangle(AppTheme.Panel, bounds);
        if (_points.Count < 2)
        {
            context.DrawText(
                new FormattedText(
                    "暂无权益数据",
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(AppTheme.UiFontFamily),
                    UiTokens.Fonts.Caption,
                    AppTheme.Muted),
                new Point(8, 8));
            return;
        }
        var min = _points.Min(point => point.Equity);
        var max = _points.Max(point => point.Equity);
        if (Math.Abs(max - min) < 1e-9)
        {
            max += 1;
            min -= 1;
        }
        var width = Math.Max(1, bounds.Width - 16);
        var height = Math.Max(1, bounds.Height - 20);
        var pen = new Pen(AppTheme.Accent, 1.4);
        var baselinePen = new Pen(AppTheme.Border, 1);
        var baselineY = bounds.Height - 10 - (float)((_initial - min) / (max - min) * height);
        context.DrawLine(
            baselinePen,
            new Point(8, baselineY),
            new Point(bounds.Width - 8, baselineY));
        Point? previous = null;
        for (var index = 0; index < _points.Count; index++)
        {
            var x = 8 + width * index / (_points.Count - 1);
            var y = bounds.Height - 10 - (_points[index].Equity - min) / (max - min) * height;
            var point = new Point(x, y);
            if (previous is { } last) context.DrawLine(pen, last, point);
            previous = point;
        }
        context.DrawText(
            new FormattedText(
                $"权益 {_points[^1].Equity:N2}",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(AppTheme.UiFontFamily),
                UiTokens.Fonts.Caption,
                AppTheme.Text),
            new Point(10, 4));
    }
}
