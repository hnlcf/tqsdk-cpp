using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using TqSdk.Contracts;

namespace TqSdk.Desktop;

/// <summary>冰山/增强冰山/TWAP 算法下单参数对话框。</summary>
internal sealed class AlgoOrderDialog : Window
{
    private readonly ComboBox _direction = new() { ItemsSource = new[] { "买入", "卖出" }, SelectedIndex = 0 };
    private readonly ComboBox _offset = new()
    {
        ItemsSource = new[] { "开仓", "平仓", "平今", "平昨" },
        SelectedIndex = 0,
    };
    private readonly ComboBox _algo = new()
    {
        ItemsSource = new[] { "冰山", "增强冰山", "TWAP" },
        SelectedIndex = 0,
    };
    private readonly ComboBox _priceMode = new()
    {
        ItemsSource = new[] { "被动", "主动" },
        SelectedIndex = 0,
    };
    private readonly NumericUpDown _volume;
    private readonly NumericUpDown _displayVolume;
    private readonly NumericUpDown _levels;
    private readonly NumericUpDown _duration;
    private readonly NumericUpDown _interval;
    private readonly NumericUpDown _offsetTicks;
    private readonly NumericUpDown _maxChildren;
    private readonly Control _levelsRow;
    private readonly Control _twapRow;
    private readonly TextBlock _hint;
    private readonly string _symbol;
    private readonly TaskCompletionSource<AlgoOrderRequestDto?> _result = new();

    private AlgoOrderDialog(string symbol, long initialVolume)
    {
        _symbol = symbol;
        Title = "算法下单";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RequestedThemeVariant = AppTheme.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        _volume = PeriodInput(initialVolume, 1, 100_000, 1);
        _displayVolume = PeriodInput(Math.Min(initialVolume, 1), 1, 100_000, 1);
        _levels = PeriodInput(2, 1, 8, 1);
        _duration = PeriodInput(300, 1, 86_400, 10);
        _interval = PeriodInput(10, 1, 3_600, 1);
        _offsetTicks = new NumericUpDown
        {
            Minimum = -50m,
            Maximum = 50m,
            Increment = 0.5m,
            Value = 0m,
            FormatString = "0.0",
            MinWidth = 120,
        };
        _maxChildren = PeriodInput(1000, 1, 100_000, 10);
        _hint = new TextBlock
        {
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
        };
        _levelsRow = Field("增强冰山并发档位", _levels);
        _twapRow = Pair("TWAP 时长(秒)", _duration, "TWAP 间隔(秒)", _interval);
        _levelsRow.IsVisible = false;
        _twapRow.IsVisible = false;
        _algo.SelectionChanged += (_, _) => UpdateMode();
        _priceMode.SelectionChanged += (_, _) => UpdateMode();
        var apply = new Button { Content = "提交", Width = 72, IsDefault = true };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        apply.Click += (_, _) => Submit();
        cancel.Click += (_, _) => CloseWithResult(null);
        Closed += (_, _) => _result.TrySetResult(null);
        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 5,
            Children =
            {
                new TextBlock
                {
                    Text = $"算法下单 · {symbol}",
                    FontWeight = FontWeight.SemiBold,
                    FontSize = UiTokens.Fonts.Section,
                },
                new TextBlock
                {
                    Text = "算法任务由 node 在服务端拆单；总量、显示量、时长等参数会写入任务快照。",
                    FontSize = UiTokens.Fonts.Caption,
                    Foreground = AppTheme.Muted,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8),
                },
                Pair("方向", _direction, "开平", _offset),
                Field("总量（手）", _volume),
                Pair("算法", _algo, "价格模式", _priceMode),
                Field("单笔显示量 / 上限", _displayVolume),
                _levelsRow,
                _twapRow,
                Pair("偏移(跳)", _offsetTicks, "最大子单", _maxChildren),
                _hint,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { cancel, apply },
                },
            },
        };
        UpdateMode();
    }

    public static Task<AlgoOrderRequestDto?> ShowAsync(Window owner, string symbol, long initialVolume)
    {
        var dialog = new AlgoOrderDialog(symbol, Math.Max(1, initialVolume));
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }

    private static NumericUpDown PeriodInput(long value, long min, long max, long increment) => new()
    {
        Minimum = min,
        Maximum = max,
        Increment = increment,
        Value = Math.Clamp(value, min, max),
        FormatString = "0",
        MinWidth = 120,
    };

    private static Control Field(string label, Control input)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("155,*"),
            Margin = new Thickness(0, 0, 0, 4),
        };
        grid.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });
        grid.Children.Add(input);
        Grid.SetColumn(input, 1);
        return grid;
    }

    private static Control Pair(string leftLabel, Control left, string rightLabel, Control right)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("120,*,10,120,*"),
            Margin = new Thickness(0, 0, 0, 4),
        };
        grid.Children.Add(new TextBlock
        {
            Text = leftLabel,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });
        grid.Children.Add(left);
        Grid.SetColumn(left, 1);
        var rightText = new TextBlock
        {
            Text = rightLabel,
            Foreground = AppTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(rightText);
        Grid.SetColumn(rightText, 2);
        grid.Children.Add(right);
        Grid.SetColumn(right, 3);
        return grid;
    }

    private void UpdateMode()
    {
        var twap = _algo.SelectedIndex == 2;
        var enhanced = _algo.SelectedIndex == 1;
        _levelsRow.IsVisible = enhanced;
        _twapRow.IsVisible = twap;
        _hint.Text = twap
            ? "TWAP：在总时长内按间隔均匀拆单；间隔必须不大于总时长。"
            : enhanced
                ? "增强冰山：同时挂 N 档，价格按档位向被动方向展开。"
                : "冰山：每次只挂一笔显示量，成交/撤销后补下一笔。";
    }

    private void Submit()
    {
        var volume = (long)(_volume.Value ?? 1);
        var display = (long)(_displayVolume.Value ?? 1);
        var levels = (int)(_levels.Value ?? 2);
        var duration = (int)(_duration.Value ?? 300);
        var interval = (int)(_interval.Value ?? 10);
        var maxChildren = (int)(_maxChildren.Value ?? 1000);
        if (volume <= 0 || display <= 0)
        {
            _hint.Text = "总量和显示量必须大于 0";
            return;
        }
        if (levels is < 1 or > 8)
        {
            _hint.Text = "并发档位必须在 1..8";
            return;
        }
        if (_algo.SelectedIndex == 2 && (duration <= 0 || interval <= 0 || interval > duration))
        {
            _hint.Text = "TWAP 时长/间隔无效（间隔不能大于时长）";
            return;
        }
        var algo = _algo.SelectedIndex switch
        {
            1 => "ENHANCED_ICEBERG",
            2 => "TWAP",
            _ => "ICEBERG",
        };
        var direction = _direction.SelectedIndex == 1 ? "SELL" : "BUY";
        var offset = _offset.SelectedIndex switch
        {
            1 => "CLOSE",
            2 => "CLOSETODAY",
            3 => "CLOSEYESTERDAY",
            _ => "OPEN",
        };
        CloseWithResult(new AlgoOrderRequestDto
        {
            Order = new InsertOrderRequestDto
            {
                InstrumentId = _symbol,
                Direction = direction,
                Offset = offset,
                PriceType = "LIMIT",
                LimitPrice = 0,
                Volume = volume,
            },
            Algo = algo,
            PriceMode = _priceMode.SelectedIndex == 1 ? "ACTIVE" : "PASSIVE",
            DisplayVolume = display,
            Levels = levels,
            DurationSec = duration,
            IntervalSec = interval,
            PriceOffsetTicks = (double)(_offsetTicks.Value ?? 0m),
            MaxChildren = maxChildren,
        });
    }

    private void CloseWithResult(AlgoOrderRequestDto? value)
    {
        _result.TrySetResult(value);
        Close();
    }
}

/// <summary>算法任务列表：定时刷新 node /algos，并支持撤销活动任务。</summary>
internal sealed class AlgoOrdersWindow : Window
{
    private readonly Func<Task<AlgoListResponseDto>> _list;
    private readonly Func<string, Task<(bool Success, string Message)>> _cancel;
    private readonly StackPanel _rows = new() { Spacing = 3 };
    private readonly TextBlock _status = new()
    {
        FontSize = UiTokens.Fonts.Label,
        Foreground = AppTheme.Muted,
        Margin = new Thickness(0, 6, 0, 0),
    };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _busy;

    public AlgoOrdersWindow(
        Func<Task<AlgoListResponseDto>> list,
        Func<string, Task<(bool Success, string Message)>> cancel)
    {
        _list = list;
        _cancel = cancel;
        Title = "算法任务";
        Width = 940;
        Height = 455;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RequestedThemeVariant = AppTheme.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(14),
                Children =
                {
                    new TextBlock
                    {
                        Text = "算法任务",
                        FontWeight = FontWeight.SemiBold,
                        FontSize = UiTokens.Fonts.Section,
                        Margin = new Thickness(0, 0, 0, 2),
                    },
                    new TextBlock
                    {
                        Text = "每秒刷新 /algos；撤销会同时取消该任务的活动子单。",
                        FontSize = UiTokens.Fonts.Caption,
                        Foreground = AppTheme.Muted,
                        Margin = new Thickness(0, 0, 0, 8),
                    },
                    HeaderRow(),
                    _rows,
                    _status,
                },
            },
        };
        _timer.Tick += async (_, _) => await RefreshAsync();
        Opened += async (_, _) => { await RefreshAsync(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    private static Control HeaderRow()
    {
        var grid = RowGrid();
        AddCell(grid, "任务", 0, bold: true);
        AddCell(grid, "算法", 1, bold: true);
        AddCell(grid, "合约", 2, bold: true);
        AddCell(grid, "方向/开平", 3, bold: true);
        AddCell(grid, "状态", 4, bold: true);
        AddCell(grid, "成交/总量", 5, bold: true);
        AddCell(grid, "消息", 6, bold: true);
        AddCell(grid, "操作", 7, bold: true);
        return grid;
    }

    private static Grid RowGrid() => new()
    {
        ColumnDefinitions = new ColumnDefinitions("80,110,110,110,80,90,220,60"),
        Margin = new Thickness(0, 1),
    };

    private static void AddCell(Grid grid, string text, int column, bool bold = false, Control? control = null)
    {
        control ??= new TextBlock
        {
            Text = text,
            FontSize = UiTokens.Fonts.Caption,
            Foreground = bold ? AppTheme.Text : AppTheme.Muted,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0),
        };
        if (control is TextBlock block && bold) block.Foreground = AppTheme.Text;
        grid.Children.Add(control);
        Grid.SetColumn(control, column);
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var data = await _list();
            _rows.Children.Clear();
            if (data.Algos.Count == 0)
            {
                _rows.Children.Add(new TextBlock
                {
                    Text = "暂无算法任务",
                    FontSize = UiTokens.Fonts.Label,
                    Foreground = AppTheme.Muted,
                    Margin = new Thickness(4, 12),
                });
            }
            foreach (var algo in data.Algos.OrderBy(item => item.TaskId, StringComparer.Ordinal))
            {
                var grid = RowGrid();
                AddCell(grid, algo.TaskId, 0);
                AddCell(grid, algo.Algo, 1);
                AddCell(grid, algo.Symbol, 2);
                AddCell(grid, $"{algo.Direction}/{algo.Offset}", 3);
                AddCell(grid, algo.Status, 4);
                AddCell(grid, $"{algo.FilledVolume}/{algo.TargetVolume}", 5);
                AddCell(grid, algo.Message, 6);
                var cancel = new Button
                {
                    Content = "撤销",
                    FontSize = UiTokens.Fonts.Caption,
                    Height = 20,
                    Padding = new Thickness(6, 0),
                };
                cancel.Click += async (_, _) =>
                {
                    cancel.IsEnabled = false;
                    var result = await _cancel(algo.TaskId);
                    _status.Text = result.Message;
                    await RefreshAsync();
                };
                AddCell(grid, "", 7, control: cancel);
                _rows.Children.Add(grid);
            }
            _status.Text = $"账户 {data.Account} · {data.Algos.Count} 个任务 · "
                           + $"{DateTime.Now:HH:mm:ss}";
        }
        catch (Exception exception)
        {
            _status.Text = "算法任务刷新失败: " + exception.Message;
        }
        finally
        {
            _busy = false;
        }
    }
}
