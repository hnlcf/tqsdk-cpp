using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TqSdk.Chart.Core;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;
using TqSdk.Table;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed class StrategyListWidget : UserControl
{
    private readonly StrategyWorkbenchState _state;
    private readonly ListBox _list = new();
    private readonly StackPanel _details = new() { Spacing = 5 };
    private readonly TextBlock _status = new() { Text = "策略未加载", Foreground = AppTheme.Muted };
    private readonly TextBlock _sessionStatus = new()
    {
        Foreground = AppTheme.Muted,
        FontSize = UiTokens.Fonts.Caption,
        TextWrapping = TextWrapping.Wrap,
    };
    private bool _refreshing;
    private string? _detailsDescriptorId;
    private string _detailsAccounts = "";
    private string _descriptorSignature = "";
    private Button? _startButton;
    private Button? _stopButton;
    private Button? _backtestButton;
    private bool _backtestMode = true;

    public StrategyListWidget(StrategyWorkbenchState state)
    {
        _state = state;
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,4,320"),
        };
        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 5),
            Background = AppTheme.Surface,
        };
        var refresh = Button("刷新");
        refresh.Click += async (_, _) => await RefreshAsync();
        var import = Button("导入策略…");
        import.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window window)
            {
                await PluginManagerWindow.ShowAsync(window);
                await _state.Controller.ReloadHostAsync();
                _state.Notify();
            }
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
        };
        actions.Children.Add(refresh);
        actions.Children.Add(import);
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);
        header.Children.Add(_status);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _list.Background = AppTheme.Panel;
        _list.BorderBrush = AppTheme.Border;
        _list.BorderThickness = new Thickness(1);
        _list.SelectionChanged += (_, _) => OnSelectionChanged();
        Grid.SetRow(_list, 1);
        root.Children.Add(_list);

        var splitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Background = AppTheme.Border,
            Height = 5,
            Margin = new Thickness(0, 4),
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
        };
        Grid.SetRow(splitter, 2);
        root.Children.Add(splitter);

        var detailsHost = new Border
        {
            MinHeight = 180,
            Margin = new Thickness(0, 2, 0, 0),
            Background = AppTheme.Panel,
            Padding = new Thickness(8),
            Child = new ScrollViewer
            {
                Content = _details,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };
        Grid.SetRow(detailsHost, 3);
        root.Children.Add(detailsHost);
        Content = root;
        Loaded += async (_, _) =>
        {
            _state.Changed += OnStateChanged;
            Rebuild();
            await RefreshAsync();
        };
        Unloaded += (_, _) => _state.Changed -= OnStateChanged;
    }

    private void OnStateChanged() => Rebuild();

    private void Rebuild()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var descriptors = _state.Controller.Descriptors;
            var signature = string.Join(
                '|',
                descriptors.Select(item => $"{item.Id}:{item.Version}:{item.Name}"));
            if (!string.Equals(signature, _descriptorSignature, StringComparison.Ordinal))
            {
                _descriptorSignature = signature;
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
            }

            var selectedId = _state.SelectedDescriptorId;
            var selectedIndex = descriptors
                .Select((descriptor, index) => (descriptor, index))
                .FirstOrDefault(item => item.descriptor.Id == selectedId)
                .index;
            if (descriptors.Count > 0)
            {
                var target = Math.Clamp(selectedIndex, 0, descriptors.Count - 1);
                if (_list.SelectedIndex != target) _list.SelectedIndex = target;
                if (string.IsNullOrWhiteSpace(_state.SelectedDescriptorId))
                {
                    _state.SelectDescriptor(descriptors[target].Id);
                }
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
        contractBox.LostFocus += (_, _) => _state.SetContract(descriptor.Id, contractBox.Text);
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
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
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

        var range = _state.BacktestRangeFor(descriptor);
        var startPicker = new DateTimePickerField(TimeSpan.Zero)
        {
            Value = range.StartMs,
        };
        var endPicker = new DateTimePickerField(new TimeSpan(23, 59, 59))
        {
            Value = range.EndMs,
        };
        void SaveRange() => _state.SetBacktestRange(
            descriptor.Id,
            startPicker.Value,
            endPicker.Value);
        startPicker.Changed += SaveRange;
        endPicker.Changed += SaveRange;
        _details.Children.Add(new TextBlock
        {
            Text = "回测开始（日历点选；留空=尽早，最多 5 万根）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _details.Children.Add(startPicker);
        _details.Children.Add(new TextBlock
        {
            Text = "回测结束（日历点选；留空=最新数据，回测结束自动生成汇总）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _details.Children.Add(endPicker);
        var capital = new TextBox
        {
            Text = _state.BacktestInitialCapitalFor(descriptor).ToString("G"),
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
            BorderBrush = AppTheme.Border,
        };
        ToolTip.SetTip(capital, "回测模拟账户初始资金，默认一千万");
        capital.LostFocus += (_, _) =>
        {
            if (double.TryParse(capital.Text, out var parsed))
            {
                _state.SetBacktestInitialCapital(descriptor.Id, parsed);
            }
        };
        _details.Children.Add(new TextBlock
        {
            Text = "回测初始资金（仅本地模拟账户，默认 10,000,000）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _details.Children.Add(capital);
        var replayDelays = new[] { 0, 5, 20, 100 };
        var replayLabels = new[] { "极速（不等待）", "快速（5ms/根）", "标准（20ms/根）", "慢速（100ms/根）" };
        var selectedReplay = Array.IndexOf(
            replayDelays,
            replayDelays.OrderBy(value => Math.Abs(value - _state.BacktestReplayMs)).First());
        var replay = new ComboBox
        {
            ItemsSource = replayLabels,
            SelectedIndex = Math.Clamp(selectedReplay, 0, replayLabels.Length - 1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
        };
        replay.SelectionChanged += (_, _) =>
        {
            var index = Math.Clamp(replay.SelectedIndex, 0, replayDelays.Length - 1);
            _state.BacktestReplayMs = replayDelays[index];
        };
        _details.Children.Add(new TextBlock
        {
            Text = "回放速度（K 线/成交/权益实时推进，不是一次算完）",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        _details.Children.Add(replay);

        var execution = _state.ExecutionFor(descriptor);
        _details.Children.Add(new TextBlock
        {
            Text = "运行模式",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        var mode = new ComboBox
        {
            ItemsSource = new[] { "回测（本地模拟账户）", "实盘（CTP / TQ TD）" },
            SelectedIndex = execution.Mode == StrategyExecutionMode.Shadow ? 0 : 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
        };
        _details.Children.Add(mode);
        var accounts = _state.Accounts;
        var selectedAccount = accounts.FirstOrDefault(
                                 item => string.Equals(item.Id, execution.AccountId, StringComparison.Ordinal))
                             ?? accounts.FirstOrDefault();
        var account = new ComboBox
        {
            ItemsSource = accounts,
            SelectedItem = selectedAccount,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
            IsEnabled = mode.SelectedIndex == 1,
        };
        _details.Children.Add(new TextBlock
        {
            Text = "实盘账户（CTP 直连 / TQ TD，需已连接 node；启动需 TQSDK_ALLOW_STRATEGY_LIVE=1）",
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
                    Text = "执行层最大净持仓（0=不限制）",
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
                ? Math.Clamp(value, 0, 10_000)
                : 0;
            _state.SetExecution(
                descriptor.Id,
                execution with
                {
                    Mode = mode.SelectedIndex == 0
                        ? StrategyExecutionMode.Shadow
                        : StrategyExecutionMode.Live,
                    AccountId = (account.SelectedItem as StrategyTradingAccount)?.Id
                                ?? _state.DefaultAccountId,
                    MaxPosition = parsedMax,
                    AllowShort = allowShort.IsChecked == true,
                });
        }
        mode.SelectionChanged += (_, _) =>
        {
            account.IsEnabled = mode.SelectedIndex == 1;
            _backtestMode = mode.SelectedIndex == 0;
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
        var backtest = Button("回测");
        backtest.Click += async (_, _) =>
        {
            SaveRange();
            var selectedRange = _state.BacktestRangeFor(descriptor);
            await RunBacktestAsync(
                descriptor,
                selectedRange.StartMs,
                selectedRange.EndMs,
                _state.BacktestInitialCapitalFor(descriptor),
                _state.BacktestReplayMs);
        };
        _startButton = start;
        _stopButton = stop;
        _backtestButton = backtest;
        void UpdateStartLabel()
        {
            _backtestMode = mode.SelectedIndex == 0;
            if (start is not null) start.Content = "启动实盘";
            if (start is not null) start.IsEnabled = !_backtestMode;
            if (_backtestButton is not null) _backtestButton.IsEnabled = _backtestMode;
        }
        UpdateStartLabel();
        buttons.Children.Add(start);
        buttons.Children.Add(stop);
        buttons.Children.Add(backtest);
        _details.Children.Add(buttons);
        _details.Children.Add(_sessionStatus);
        UpdateStatus();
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
                    $"策略 {descriptor.Name} 将通过账户 {settings.AccountId}"
                    + "（CTP 直连 / TQ TD）真实报单。"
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
            _state.SelectSession(descriptor.Id);
        }
        catch (Exception exception)
        {
            _status.Text = "启动失败: " + exception.Message;
            _status.Foreground = AppTheme.Up;
        }
    }

    private async Task RunBacktestAsync(
        StrategyDescriptor descriptor,
        long? startMs,
        long? endMs,
        double initialCapital,
        int replayDelayMs)
    {
        try
        {
            await _state.Controller.StartBacktestAsync(
                descriptor,
                _state.ParametersFor(descriptor),
                _state.SelectedPeriodNs,
                _state.ContractFor(descriptor),
                startMs,
                endMs,
                initialCapital,
                replayDelayMs);
            _state.SelectSession(descriptor.Id);
        }
        catch (Exception exception)
        {
            _status.Text = "回测启动失败: " + exception.Message;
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
        var selected = _state.SelectedSession;
        var selectedRunning = selected?.IsRunning == true;
        if (_startButton is not null) _startButton.IsEnabled = !_backtestMode && !selectedRunning;
        if (_stopButton is not null) _stopButton.IsEnabled = selectedRunning;
        if (_backtestButton is not null) _backtestButton.IsEnabled = _backtestMode && !selectedRunning;
        _sessionStatus.Text = selected is null
            ? "未运行"
            : selected.IsBacktest
                ? $"回测中/已完成 {selected.BacktestProgress:P0} · 权益 {selected.Account.Equity:N2}"
                : $"{selected.Status} · 持仓/权益 {selected.Account.Equity:N2}";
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
    private readonly TextBlock _stats = new() { Foreground = AppTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _logs = new();
    private readonly ListBox _intents = new();
    private readonly TradingTableView<StrategyFillRow> _fillsTable;
    private readonly TradingTableView<StrategyExecutionRow> _executionsTable;
    private readonly TradingTableView<BacktestMetricRow> _summaryTable;
    private readonly EquityCurveControl _equity = new();
    private readonly TabControl _tabs = new()
    {
        Padding = new Thickness(0),
        VerticalAlignment = VerticalAlignment.Stretch,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private BacktestSummary? _summaryAutoSelectedFor;
    private int _lastLogCount;
    private int _lastIntentCount;
    private int _lastFillCount;
    private int _lastExecutionCount;
    private int _lastSummaryCount;
    internal bool LastTabRowsOk { get; private set; } = true;
    internal int SelectedTabIndex => _tabs.SelectedIndex;
    private readonly ComboBox _equityMode = new()
    {
        ItemsSource = new[] { "绝对权益", "收益率 %" },
        SelectedIndex = 0,
        Width = 110,
        HorizontalAlignment = HorizontalAlignment.Left,
        Background = AppTheme.Input,
        Foreground = AppTheme.Text,
    };

    public StrategyMonitorWidget(StrategyWorkbenchState state)
    {
        _state = state;
        _fillsTable = new TradingTableView<StrategyFillRow>(
            "strategy-fills",
            new TableColumn<StrategyFillRow>[]
            {
                new() { Key = "time", Header = "时间", Width = 145, Value = row => row.TimeText },
                new() { Key = "symbol", Header = "合约", Width = 110, Value = row => row.Symbol },
                new()
                {
                    Key = "side", Header = "方向", Width = 48, Value = row => row.Side,
                    Foreground = row => row.IsBuy ? AppTheme.Up : AppTheme.Down,
                },
                new() { Key = "offset", Header = "开平", Width = 52, Value = row => row.Offset },
                new()
                {
                    Key = "qty", Header = "手数", Width = 58,
                    Alignment = HorizontalAlignment.Right, Value = row => row.Quantity, Format = "N2",
                },
                new()
                {
                    Key = "price", Header = "价格", Width = 92,
                    Alignment = HorizontalAlignment.Right, Value = row => row.Price, Format = "N2",
                },
                new()
                {
                    Key = "pnl", Header = "平仓盈亏", Width = 100,
                    Alignment = HorizontalAlignment.Right, Value = row => row.RealizedPnl, Format = "N2",
                    Foreground = row => row.RealizedPnl > 0 ? AppTheme.Up
                        : row.RealizedPnl < 0 ? AppTheme.Down : AppTheme.Muted,
                },
                new()
                {
                    Key = "commission", Header = "手续费", Width = 86,
                    Alignment = HorizontalAlignment.Right, Value = row => row.Commission, Format = "N2",
                },
                new() { Key = "reason", Header = "备注", Width = 180, Value = row => row.Reason },
            },
            rowKey: row => row.Key,
            theme: AppTheme.TableTheme,
            virtualizeRows: false);
        _fillsTable.SetEmptyText("暂无成交");

        _executionsTable = new TradingTableView<StrategyExecutionRow>(
            "strategy-executions",
            new TableColumn<StrategyExecutionRow>[]
            {
                new() { Key = "time", Header = "时间", Width = 145, Value = row => row.TimeText },
                new() { Key = "status", Header = "状态", Width = 90, Value = row => row.Status },
                new() { Key = "side", Header = "方向", Width = 46, Value = row => row.Side },
                new() { Key = "offset", Header = "开平", Width = 52, Value = row => row.Offset },
                new() { Key = "symbol", Header = "合约", Width = 105, Value = row => row.Symbol },
                new()
                {
                    Key = "qty", Header = "手数", Width = 56,
                    Alignment = HorizontalAlignment.Right, Value = row => row.Quantity, Format = "N0",
                },
                new()
                {
                    Key = "price", Header = "限价", Width = 90,
                    Alignment = HorizontalAlignment.Right, Value = row => row.LimitPrice, Format = "N3",
                },
                new() { Key = "order", Header = "订单号", Width = 120, Value = row => row.OrderId },
                new() { Key = "error", Header = "错误", Width = 180, Value = row => row.Error },
            },
            rowKey: row => row.Key,
            theme: AppTheme.TableTheme,
            virtualizeRows: false);
        _executionsTable.SetEmptyText("暂无委托");

        _summaryTable = new TradingTableView<BacktestMetricRow>(
            "strategy-backtest-summary",
            new TableColumn<BacktestMetricRow>[]
            {
                new() { Key = "metric", Header = "汇总指标", Width = 180, Value = row => row.Metric },
                new() { Key = "value", Header = "数值", Width = 320, Value = row => row.Value },
            },
            rowKey: row => row.Metric,
            theme: AppTheme.TableTheme,
            virtualizeRows: false);
        _summaryTable.SetEmptyText("回测完成后显示收益、夏普、胜率、盈亏比、回撤等汇总");

        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(6) };
        var top = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 4) };
        top.Children.Add(_header);
        top.Children.Add(_stats);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        _logs.VerticalAlignment = VerticalAlignment.Stretch;
        _logs.HorizontalAlignment = HorizontalAlignment.Stretch;
        _logs.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel
        {
            Orientation = Orientation.Vertical,
        });
        _intents.VerticalAlignment = VerticalAlignment.Stretch;
        _intents.HorizontalAlignment = HorizontalAlignment.Stretch;
        _intents.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel
        {
            Orientation = Orientation.Vertical,
        });
        _fillsTable.VerticalAlignment = VerticalAlignment.Stretch;
        _fillsTable.HorizontalAlignment = HorizontalAlignment.Stretch;
        _executionsTable.VerticalAlignment = VerticalAlignment.Stretch;
        _executionsTable.HorizontalAlignment = HorizontalAlignment.Stretch;
        _summaryTable.VerticalAlignment = VerticalAlignment.Stretch;
        _summaryTable.HorizontalAlignment = HorizontalAlignment.Stretch;
        _tabs.Items.Add(new TabItem
        {
            Header = "日志",
            Content = _logs,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        _tabs.Items.Add(new TabItem
        {
            Header = "意图",
            Content = _intents,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        _tabs.Items.Add(new TabItem
        {
            Header = "成交",
            Content = _fillsTable,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        _tabs.Items.Add(new TabItem
        {
            Header = "委托",
            Content = _executionsTable,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        var equityPanel = new DockPanel { LastChildFill = true };
        var equityToolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(4, 4, 4, 2),
        };
        equityToolbar.Children.Add(new TextBlock
        {
            Text = "纵轴",
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });
        equityToolbar.Children.Add(_equityMode);
        DockPanel.SetDock(equityToolbar, Dock.Top);
        equityPanel.Children.Add(equityToolbar);
        equityPanel.Children.Add(_equity);
        _tabs.Items.Add(new TabItem
        {
            Header = "权益",
            Content = equityPanel,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        _tabs.Items.Add(new TabItem
        {
            Header = "回测汇总",
            Content = _summaryTable,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        _tabs.SelectionChanged += (_, _) =>
        {
            if (_tabs.SelectedItem is TabItem { Content: Control content })
            {
                content.InvalidateMeasure();
                content.InvalidateArrange();
            }
            Dispatcher.UIThread.Post(
                () =>
                {
                    Refresh();
                    RefreshActiveTabLayout();
                },
                DispatcherPriority.Background);
        };
        root.Children.Add(_tabs);
        _equityMode.SelectionChanged += (_, _) =>
        {
            _equity.ShowPercentage = _equityMode.SelectedIndex == 1;
        };
        Content = root;
        Loaded += (_, _) =>
        {
            _state.Changed += OnStateChanged;
            Refresh();
            Dispatcher.UIThread.Post(RefreshActiveTabLayout, DispatcherPriority.Background);
        };
        Unloaded += (_, _) => _state.Changed -= OnStateChanged;
    }

    private void OnStateChanged() => Refresh();

    /// <summary>
    /// 页签内容在隐藏状态下只测量到一行。切换/回测结束时必须等新内容进入
    /// 可视树后重新布局，不能只 Refresh 数据。
    /// </summary>
    private void RefreshActiveTabLayout()
    {
        switch (_tabs.SelectedIndex)
        {
            case 0:
                RefreshListLayout(_logs);
                break;
            case 1:
                RefreshListLayout(_intents);
                break;
            case 2:
                _fillsTable.RefreshLayout();
                break;
            case 3:
                _executionsTable.RefreshLayout();
                break;
            case 5:
                _summaryTable.RefreshLayout();
                break;
        }
    }

    /// <summary>
    /// 依次切到每个监控页签，等待可视树重新布局后统计实际生成的行数。
    /// 用于 selftest：NativeAOT 下隐藏页签曾只保留一行，必须用真实容器数量验证。
    /// </summary>
    internal async Task<string> CaptureTabLayoutAsync()
    {
        if (TopLevel.GetTopLevel(this) is null)
        {
            LastTabRowsOk = false;
            return "";
        }
        var result = new List<string>();
        LastTabRowsOk = true;
        // 防止采集期间排队中的 Refresh 又把页签自动切到“回测汇总”，
        // 导致第一个页签读到错误内容（2577 行成交时尤其明显）。
        _summaryAutoSelectedFor = _state.SelectedSession?.BacktestSummary;
        for (var index = 0; index < _tabs.Items.Count; index++)
        {
            _tabs.SelectedIndex = index;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            RefreshActiveTabLayout();
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            var content = (_tabs.SelectedItem as TabItem)?.Content as Control;
            content?.UpdateLayout();
            var realizedRows = content switch
            {
                ListBox list => list.GetVisualDescendants().OfType<ListBoxItem>().Count(),
                Control control => control.GetVisualDescendants().OfType<TableViewRow>().Count(),
                _ => 0,
            };
            var dataRows = index switch
            {
                0 => _lastLogCount,
                1 => _lastIntentCount,
                2 => _lastFillCount,
                3 => _lastExecutionCount,
                5 => _lastSummaryCount,
                _ => 0,
            };
            LastTabRowsOk &= realizedRows >= dataRows;
            var label = (_tabs.SelectedItem as TabItem)?.Header?.ToString() ?? index.ToString();
            result.Add($"{label} {realizedRows}/{dataRows}");
        }
        return string.Join("; ", result);
    }

    private static void RefreshListLayout(ListBox list)
    {
        if (TopLevel.GetTopLevel(list) is null) return;
        var values = list.Items.Cast<object>().ToArray();
        list.Items.Clear();
        foreach (var value in values) list.Items.Add(value);
        list.InvalidateMeasure();
        list.InvalidateArrange();
        list.UpdateLayout();
        if (list.Items.Count == 0) return;
        if (list.Items[0] is { } first) list.ScrollIntoView(first);
        list.UpdateLayout();
        if (list.Items[list.Items.Count - 1] is { } last) list.ScrollIntoView(last);
        list.UpdateLayout();
        list.InvalidateVisual();
    }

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
            _fillsTable.SetRows([]);
            _executionsTable.SetRows([]);
            _summaryTable.SetRows([]);
            _equity.SetPoints([], 0);
            _lastLogCount = 0;
            _lastIntentCount = 0;
            _lastFillCount = 0;
            _lastExecutionCount = 0;
            _lastSummaryCount = 0;
            return;
        }
        _header.Text = $"{session.Descriptor.Name} · {Label(session)}";
        var account = session.Account;
        _stats.Text = session.IsBacktest
            ? $"回测进度 {session.BacktestProgress:P0} · 权益 {account.Equity:N2}  "
              + $"成交 {account.Fills.Count}  "
              + (session.BacktestSummary is { } summary
                  ? $"收益 {summary.TotalReturn:P2} · 回撤 {summary.MaxDrawdown:P2} · 夏普 {summary.Sharpe:F2}"
                  : "运行中…")
            : session.Execution.Mode == StrategyExecutionMode.Shadow
                ? $"权益 {account.Equity:N2}  已实现 {account.RealizedPnl:N2}  "
                  + $"手续费 {account.Commission:N2}  回撤 {account.MaxDrawdown:P1}  "
                  + $"成交 {account.Fills.Count}"
                : $"{session.Execution.Mode} account={session.Execution.AccountId}  "
                  + $"净持仓 {session.ExecutionPosition(session.Symbols.FirstOrDefault() ?? "")}  "
                  + $"委托 {session.ExecutionRecords.Count}  影权益 {account.Equity:N2}";
        var logs = session.Logs;
        _lastLogCount = logs.Count;
        SyncList(_logs, logs);
        var intents = session.Intents;
        _lastIntentCount = intents.Count;
        SyncList(
            _intents,
            intents.Select(record =>
                $"{StrategyTimeText(record.TimeMs)} {record.Kind,-14} {record.Symbol,-14} "
                + $"{record.Quantity,8:F2} {(record.Executed ? "成交" : record.Note ?? "跳过")}")
                .ToArray());
        var fills = account.Fills;
        _lastFillCount = fills.Count;
        _fillsTable.SetRows(fills
            .Select((fill, index) => new StrategyFillRow(
                $"{fill.TimeMs}-{index}",
                StrategyTimeText(fill.TimeMs),
                fill.Symbol,
                fill.IsBuy ? "买" : "卖",
                fill.IsBuy,
                fill.Quantity,
                fill.Price,
                fill.RealizedPnl,
                fill.Commission,
                fill.IsClose ? "平仓" : "开仓",
                fill.Reason ?? ""))
            .ToArray());
        _fillsTable.InvalidateMeasure();
        var executions = session.ExecutionRecords;
        _lastExecutionCount = executions.Count;
        _executionsTable.SetRows(executions
            .Select((record, index) => new StrategyExecutionRow(
                $"{record.TimeMs}-{index}",
                StrategyTimeText(record.TimeMs),
                record.Status,
                record.Side,
                record.Offset,
                record.Symbol,
                record.Quantity,
                record.LimitPrice,
                record.OrderId ?? "",
                record.Error ?? ""))
            .ToArray());
        _executionsTable.InvalidateMeasure();
        var backtestSummary = session.BacktestSummary;
        if (backtestSummary is not null
            && !ReferenceEquals(_summaryAutoSelectedFor, backtestSummary))
        {
            _summaryAutoSelectedFor = backtestSummary;
            _tabs.SelectedIndex = 5;
        }
        var summaryRows = backtestSummary?.Metrics().ToArray() ?? [];
        _lastSummaryCount = summaryRows.Length;
        _summaryTable.SetRows(summaryRows
            .Select(item => new BacktestMetricRow(item.Label, item.Value))
            .ToArray());
        _summaryTable.InvalidateMeasure();
        _equity.SetPoints(account.EquityCurve, account.InitialEquity);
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
        list.InvalidateMeasure();
        if (list.Items.Count > 0) list.ScrollIntoView(list.Items.Count - 1);
    }

    private static string Label(StrategySession session) => session.Status switch
    {
        _ when session.IsBacktest && session.Status == StrategySessionStatus.Running => "回测中",
        _ when session.IsBacktest && session.BacktestSummary is not null => "回测完成",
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
            .ToString("yyyy-MM-dd HH:mm:ss");
}

internal sealed record StrategyFillRow(
    string Key,
    string TimeText,
    string Symbol,
    string Side,
    bool IsBuy,
    double Quantity,
    double Price,
    double RealizedPnl,
    double Commission,
    string Offset,
    string Reason);

internal sealed record StrategyExecutionRow(
    string Key,
    string TimeText,
    string Status,
    string Side,
    string Offset,
    string Symbol,
    double Quantity,
    double LimitPrice,
    string OrderId,
    string Error);

internal sealed record BacktestMetricRow(string Metric, string Value);

internal sealed class EquityCurveControl : Control
{
    private IReadOnlyList<EquityPoint> _points = [];
    private double _initial;
    private bool _showPercentage;

    public bool ShowPercentage
    {
        get => _showPercentage;
        set
        {
            if (_showPercentage == value) return;
            _showPercentage = value;
            InvalidateVisual();
        }
    }

    public void SetPoints(IReadOnlyList<EquityPoint> points, double initialEquity)
    {
        _points = points;
        _initial = Math.Max(1e-9, initialEquity);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        context.FillRectangle(AppTheme.Panel, bounds);
        if (_points.Count < 2)
        {
            context.DrawText(
                Text("暂无权益数据", UiTokens.Fonts.Caption, AppTheme.Muted),
                new Point(8, 8));
            return;
        }
        const double left = 62;
        const double right = 12;
        const double top = 24;
        const double bottom = 24;
        var width = Math.Max(1, bounds.Width - left - right);
        var height = Math.Max(1, bounds.Height - top - bottom);
        var values = _points
            .Select(point => ShowPercentage ? (point.Equity / _initial - 1) * 100 : point.Equity)
            .ToArray();
        var baseValue = ShowPercentage ? 0 : _initial;
        var min = Math.Min(values.Min(), baseValue);
        var max = Math.Max(values.Max(), baseValue);
        if (Math.Abs(max - min) < 1e-9)
        {
            max += ShowPercentage ? 1 : 1;
            min -= ShowPercentage ? 1 : 1;
        }
        var padding = (max - min) * 0.08;
        min -= padding;
        max += padding;
        var gridPen = new Pen(AppTheme.Border, 1);
        for (var step = 0; step <= 4; step++)
        {
            var y = top + height * step / 4;
            context.DrawLine(gridPen, new Point(left, y), new Point(left + width, y));
            var value = max - (max - min) * step / 4;
            var label = ShowPercentage ? $"{value:F1}%" : value.ToString("N0");
            context.DrawText(
                Text(label, UiTokens.Fonts.Caption, AppTheme.Muted),
                new Point(4, y - 8));
        }
        for (var step = 0; step <= 3; step++)
        {
            var x = left + width * step / 3;
            context.DrawLine(gridPen, new Point(x, top), new Point(x, top + height));
            var index = (int)Math.Round((_points.Count - 1) * step / 3.0);
            var label = DateTimeOffset.FromUnixTimeMilliseconds(_points[index].TimeMs)
                .ToOffset(TimeSpan.FromHours(8))
                .ToString("MM-dd HH:mm");
            var text = Text(label, UiTokens.Fonts.Caption, AppTheme.Muted);
            context.DrawText(text, new Point(x - text.Width / 2, top + height + 4));
        }
        var baselineY = top + height * (max - baseValue) / (max - min);
        context.DrawLine(
            new Pen(AppTheme.Border, 1.2),
            new Point(left, baselineY),
            new Point(left + width, baselineY));
        var pen = new Pen(AppTheme.Accent, 1.4);
        Point? previous = null;
        for (var index = 0; index < values.Length; index++)
        {
            var x = left + width * index / Math.Max(1, values.Length - 1);
            var y = top + height * (max - values[index]) / (max - min);
            var point = new Point(x, y);
            if (previous is { } last) context.DrawLine(pen, last, point);
            previous = point;
        }
        var title = ShowPercentage
            ? $"权益收益率 {values[^1]:F2}%"
            : $"权益 {values[^1]:N2}";
        context.DrawText(Text(title, UiTokens.Fonts.Caption, AppTheme.Text), new Point(left, 4));
    }

    private static FormattedText Text(string value, double size, IBrush brush) =>
        new(
            value,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(AppTheme.UiFontFamily),
            size,
            brush);
}
