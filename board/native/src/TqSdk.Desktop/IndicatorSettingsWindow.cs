using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TqSdk.Desktop;

/// <summary>指标参数编辑对话框：返回规范化后的设置，取消返回 null。</summary>
internal sealed class IndicatorSettingsWindow : Window
{
    private readonly NumericUpDown _emaFast;
    private readonly NumericUpDown _emaSlow;
    private readonly NumericUpDown _bollPeriod;
    private readonly NumericUpDown _bollMultiplier;
    private readonly NumericUpDown _rsiPeriod;
    private readonly NumericUpDown _macdFast;
    private readonly NumericUpDown _macdSlow;
    private readonly NumericUpDown _macdSignal;
    private readonly NumericUpDown _atrPeriod;
    private readonly TaskCompletionSource<IndicatorSettings?> _result = new();

    private IndicatorSettingsWindow(IndicatorSettings initial)
    {
        Title = "指标参数";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;

        _emaFast = PeriodInput(initial.EmaFast);
        _emaSlow = PeriodInput(initial.EmaSlow);
        _bollPeriod = PeriodInput(initial.BollPeriod);
        _bollMultiplier = new NumericUpDown
        {
            Minimum = 0.1m,
            Maximum = 10m,
            Increment = 0.1m,
            Value = (decimal)initial.BollMultiplier,
            FormatString = "0.0",
            MinWidth = 120,
        };
        _rsiPeriod = PeriodInput(initial.RsiPeriod);
        _macdFast = PeriodInput(initial.MacdFast);
        _macdSlow = PeriodInput(initial.MacdSlow);
        _macdSignal = PeriodInput(initial.MacdSignal);
        _atrPeriod = PeriodInput(initial.AtrPeriod);

        var apply = new Button { Content = "应用", Width = 72, IsDefault = true };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        var reset = new Button { Content = "恢复默认", Width = 88 };
        apply.Click += (_, _) => CloseWithResult(ReadSettings());
        cancel.Click += (_, _) => CloseWithResult(null);
        reset.Click += (_, _) => Fill(IndicatorSettings.Default);
        Closed += (_, _) => _result.TrySetResult(null);

        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "指标参数", FontWeight = FontWeight.SemiBold, FontSize = UiTokens.Fonts.Section },
                new TextBlock
                {
                    Text = "周期范围 1–500；快线必须小于慢线，越界或反序会自动纠正。",
                    FontSize = UiTokens.Fonts.Caption,
                    Foreground = AppTheme.Muted,
                    Margin = new Thickness(0, 0, 0, 10),
                    TextWrapping = TextWrapping.Wrap,
                },
                Field("EMA 快线", _emaFast),
                Field("EMA 慢线", _emaSlow),
                Field("BOLL 周期", _bollPeriod),
                Field("BOLL 倍数", _bollMultiplier),
                Field("RSI 周期", _rsiPeriod),
                Field("MACD 快线", _macdFast),
                Field("MACD 慢线", _macdSlow),
                Field("MACD 信号", _macdSignal),
                Field("ATR 周期", _atrPeriod),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children = { reset, cancel, apply },
                },
            },
        };
    }

    public static Task<IndicatorSettings?> ShowAsync(Window owner, IndicatorSettings initial)
    {
        var dialog = new IndicatorSettingsWindow(initial);
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }

    private static NumericUpDown PeriodInput(int value) => new()
    {
        Minimum = 1m,
        Maximum = 500m,
        Increment = 1m,
        Value = value,
        FormatString = "0",
        MinWidth = 120,
    };

    private static Control Field(string label, NumericUpDown input)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("110,*"),
            Margin = new Thickness(0, 0, 0, 5),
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

    private void Fill(IndicatorSettings settings)
    {
        _emaFast.Value = settings.EmaFast;
        _emaSlow.Value = settings.EmaSlow;
        _bollPeriod.Value = settings.BollPeriod;
        _bollMultiplier.Value = (decimal)settings.BollMultiplier;
        _rsiPeriod.Value = settings.RsiPeriod;
        _macdFast.Value = settings.MacdFast;
        _macdSlow.Value = settings.MacdSlow;
        _macdSignal.Value = settings.MacdSignal;
        _atrPeriod.Value = settings.AtrPeriod;
    }

    private IndicatorSettings ReadSettings() => new IndicatorSettings
    {
        EmaFast = (int)(_emaFast.Value ?? 20),
        EmaSlow = (int)(_emaSlow.Value ?? 60),
        BollPeriod = (int)(_bollPeriod.Value ?? 20),
        BollMultiplier = (double)(_bollMultiplier.Value ?? 2m),
        RsiPeriod = (int)(_rsiPeriod.Value ?? 14),
        MacdFast = (int)(_macdFast.Value ?? 12),
        MacdSlow = (int)(_macdSlow.Value ?? 26),
        MacdSignal = (int)(_macdSignal.Value ?? 9),
        AtrPeriod = (int)(_atrPeriod.Value ?? 14),
    }.Normalized();

    private void CloseWithResult(IndicatorSettings? value)
    {
        _result.TrySetResult(value);
        Close();
    }
}
