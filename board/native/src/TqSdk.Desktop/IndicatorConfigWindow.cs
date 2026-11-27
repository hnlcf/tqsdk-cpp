using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Chart.Core;
using TqSdk.Indicator.Contracts;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record IndicatorConfigResult(
    bool Enabled,
    Dictionary<string, double> Parameters,
    Dictionary<string, PluginOutputConfig> Outputs,
    bool Uninstall);

/// <summary>单个指标的详细配置：输入参数 + 输出显示/线型/粗细/颜色。</summary>
internal sealed class IndicatorConfigWindow : Window
{
    private readonly TaskCompletionSource<IndicatorConfigResult?> _result = new();
    private readonly IndicatorDescriptor _descriptor;
    private readonly CheckBox _enabled;
    private readonly List<(IndicatorParameterDescriptor Parameter, Control Control)> _parameters = [];
    private readonly List<(
        IndicatorOutputDescriptor Output,
        CheckBox Visible,
        TextBox? Pane,
        ComboBox Style,
        NumericUpDown Width,
        IndicatorColorPicker Color)> _outputs = [];
    private readonly bool _allowUninstall;

    private IndicatorConfigWindow(
        IndicatorDescriptor descriptor,
        bool enabled,
        IReadOnlyDictionary<string, double> parameters,
        IReadOnlyDictionary<string, PluginOutputConfig> outputs,
        bool allowPane,
        bool allowUninstall)
    {
        _descriptor = descriptor;
        _allowUninstall = allowUninstall;
        Title = $"指标配置 · {descriptor.Name}";
        Width = allowPane ? 720 : 660;
        Height = 600;
        MinWidth = 520;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;

        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = descriptor.Name,
            FontSize = UiTokens.Fonts.Section,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Text,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{descriptor.Id} · {descriptor.Version}",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
        });
        _enabled = new CheckBox
        {
            Content = "显示该指标",
            IsChecked = enabled,
            FontSize = UiTokens.Fonts.Label,
            Foreground = AppTheme.Text,
            Margin = new Thickness(0, 4, 0, 2),
        };
        panel.Children.Add(_enabled);

        panel.Children.Add(new TextBlock
        {
            Text = "输入参数",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
            Margin = new Thickness(0, 6, 0, 0),
        });
        foreach (var parameter in descriptor.Parameters)
        {
            var value = parameters.TryGetValue(parameter.Id, out var configured)
                ? configured
                : parameter.Default;
            var control = BuildParameterControl(parameter, value);
            _parameters.Add((parameter, control));
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("160,*"),
                Margin = new Thickness(0, 1, 0, 1),
            };
            row.Children.Add(new TextBlock
            {
                Text = parameter.Label,
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(control);
            Grid.SetColumn(control, 1);
            panel.Children.Add(row);
        }
        if (descriptor.Parameters.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "该指标没有输入参数。",
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = allowPane
                ? "输出（可见 / 面板 / 线型 / 粗细 / 颜色）"
                : "输出（可见 / 线型 / 粗细 / 颜色）",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
            Margin = new Thickness(0, 8, 0, 0),
        });
        panel.Children.Add(BuildOutputHeader(allowPane));
        foreach (var output in descriptor.Outputs)
        {
            outputs.TryGetValue(output.Id, out var configured);
            var visible = new CheckBox
            {
                Content = output.Title,
                IsChecked = configured?.Visible ?? true,
                FontSize = UiTokens.Fonts.Caption,
                Foreground = AppTheme.Text,
                VerticalAlignment = VerticalAlignment.Center,
            };
            TextBox? pane = allowPane
                ? new TextBox
                {
                    Text = configured?.Pane ?? "",
                    PlaceholderText = output.Pane,
                    FontSize = UiTokens.Fonts.Caption,
                    Height = 24,
                    Margin = new Thickness(6, 0, 4, 0),
                }
                : null;
            var style = new ComboBox
            {
                ItemsSource = new[] { "实线", "虚线", "点线" },
                SelectedIndex = (int)(configured?.LineStyle ?? ChartLineStyle.Solid),
                FontSize = UiTokens.Fonts.Caption,
                Height = 24,
                Margin = new Thickness(6, 0, 4, 0),
            };
            var width = new NumericUpDown
            {
                Minimum = 0.5m,
                Maximum = 4m,
                Increment = 0.5m,
                Value = (decimal)(configured?.LineWidth ?? 1.1),
                FormatString = "0.0",
                ShowButtonSpinner = false,
                FontSize = UiTokens.Fonts.Caption,
                Height = 24,
                Margin = new Thickness(0, 0, 4, 0),
            };
            ToolTip.SetTip(width, "线宽/粗细：0.5–4.0，可直接输入");
            var fallbackColor = AppTheme.IsLight
                ? output.ColorLight ?? output.ColorDark
                : output.ColorDark ?? output.ColorLight;
            var color = new IndicatorColorPicker(configured?.Color, fallbackColor);
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(
                    allowPane ? "*,100,80,88,105" : "*,80,88,105"),
                Margin = new Thickness(0, 2, 0, 2),
            };
            row.Children.Add(visible);
            var column = 1;
            if (pane is not null)
            {
                row.Children.Add(pane);
                Grid.SetColumn(pane, column++);
            }
            row.Children.Add(style);
            row.Children.Add(width);
            row.Children.Add(color);
            Grid.SetColumn(style, column++);
            Grid.SetColumn(width, column++);
            Grid.SetColumn(color, column++);
            panel.Children.Add(row);
            _outputs.Add((output, visible, pane, style, width, color));
        }

        var reset = new Button { Content = "恢复默认", Width = 88 };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        var apply = new Button { Content = "应用", Width = 72, IsDefault = true };
        reset.Click += (_, _) => FillDefaults();
        cancel.Click += (_, _) => CloseWithResult(null);
        apply.Click += (_, _) => CloseWithResult(ReadResult(uninstall: false));
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { reset, cancel, apply },
        };
        if (allowUninstall)
        {
            var uninstall = new Button
            {
                Content = "卸载插件",
                Width = 88,
                Margin = new Thickness(0, 10, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            uninstall.Click += (_, _) => CloseWithResult(ReadResult(uninstall: true));
            // Put uninstall on the same row, left of the action buttons.
            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            footer.Children.Add(uninstall);
            footer.Children.Add(buttons);
            Grid.SetColumn(buttons, 2);
            panel.Children.Add(footer);
        }
        else
        {
            panel.Children.Add(buttons);
        }

        Content = new ScrollViewer
        {
            Content = panel,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Closed += (_, _) => _result.TrySetResult(null);
    }

    public static Task<IndicatorConfigResult?> ShowAsync(
        Window owner,
        IndicatorDescriptor descriptor,
        bool enabled,
        IReadOnlyDictionary<string, double> parameters,
        IReadOnlyDictionary<string, PluginOutputConfig> outputs,
        bool allowPane,
        bool allowUninstall = false)
    {
        var dialog = new IndicatorConfigWindow(
            descriptor, enabled, parameters, outputs, allowPane, allowUninstall);
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }

    private static Grid BuildOutputHeader(bool allowPane)
    {
        var columns = allowPane ? "*,100,80,88,105" : "*,80,88,105";
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(columns),
            Margin = new Thickness(0, 2, 0, 0),
        };
        var labels = allowPane
            ? new[] { "显示", "面板", "线型", "粗细", "颜色" }
            : new[] { "显示", "线型", "粗细", "颜色" };
        for (var index = 0; index < labels.Length; index++)
        {
            var label = new TextBlock
            {
                Text = labels[index],
                FontSize = UiTokens.Fonts.Caption,
                Foreground = AppTheme.Subtle,
                Margin = new Thickness(4, 0, 4, 0),
            };
            grid.Children.Add(label);
            Grid.SetColumn(label, index);
        }
        return grid;
    }

    private static Control BuildParameterControl(
        IndicatorParameterDescriptor parameter,
        double value)
    {
        if (parameter.Kind == IndicatorParameterKind.Bool)
        {
            return new CheckBox
            {
                IsChecked = value >= 0.5,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
        }
        return new NumericUpDown
        {
            Minimum = (decimal)parameter.Min,
            Maximum = (decimal)parameter.Max,
            Increment = parameter.Step > 0 ? (decimal)parameter.Step : 1m,
            Value = (decimal)value,
            FormatString = parameter.Kind == IndicatorParameterKind.Float ? "0.###" : "0",
            Width = 150,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
    }

    private IndicatorConfigResult ReadResult(bool uninstall)
    {
        var parameters = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (parameter, control) in _parameters)
        {
            parameters[parameter.Id] = control switch
            {
                CheckBox checkBox => checkBox.IsChecked == true ? 1 : 0,
                NumericUpDown numeric => (double)(numeric.Value ?? (decimal)parameter.Default),
                _ => parameter.Default,
            };
        }
        var outputs = new Dictionary<string, PluginOutputConfig>(StringComparer.Ordinal);
        foreach (var (output, visible, pane, style, width, color) in _outputs)
        {
            outputs[output.Id] = new PluginOutputConfig
            {
                Visible = visible.IsChecked == true,
                Pane = string.IsNullOrWhiteSpace(pane?.Text) ? null : pane.Text,
                Color = color.HexValue,
                LineStyle = style.SelectedIndex switch
                {
                    1 => ChartLineStyle.Dashed,
                    2 => ChartLineStyle.Dotted,
                    _ => ChartLineStyle.Solid,
                },
                LineWidth = (double)(width.Value ?? 1.1m),
            };
        }
        return new IndicatorConfigResult(
            _enabled.IsChecked == true,
            parameters,
            outputs,
            uninstall);
    }

    private void FillDefaults()
    {
        _enabled.IsChecked = true;
        foreach (var (parameter, control) in _parameters)
        {
            switch (control)
            {
                case CheckBox checkBox:
                    checkBox.IsChecked = parameter.Default >= 0.5;
                    break;
                case NumericUpDown numeric:
                    numeric.Value = (decimal)parameter.Default;
                    break;
            }
        }
        foreach (var (_, visible, pane, style, width, color) in _outputs)
        {
            visible.IsChecked = true;
            if (pane is not null) pane.Text = "";
            style.SelectedIndex = 0;
            width.Value = 1.1m;
            color.ResetToDefault();
        }
    }

    private void CloseWithResult(IndicatorConfigResult? result)
    {
        _result.TrySetResult(result);
        Close();
    }
}
