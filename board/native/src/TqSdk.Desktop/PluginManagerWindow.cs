using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Indicator.Contracts;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record PluginManagerResult(
    PluginIndicatorSettings Settings,
    IReadOnlyList<string> RemovedPluginIds);

/// <summary>
/// 用户指标插件的开关和参数编辑。控件由 descriptor 动态生成；
/// 内置指标参数仍由 IndicatorSettingsWindow 管理。
/// </summary>
internal sealed class PluginManagerWindow : Window
{
    private readonly TaskCompletionSource<PluginManagerResult?> _result = new();
    private readonly List<PluginEditor> _editors = [];
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    private readonly PluginIndicatorSettings _settings;

    private sealed record PluginEditor(
        IndicatorDescriptor Descriptor,
        CheckBox Enabled,
        List<(IndicatorParameterDescriptor Parameter, Control Control)> Parameters,
        List<(IndicatorOutputDescriptor Output, CheckBox Visible, TextBox Pane, TextBox Color)> Outputs);

    private PluginManagerWindow(
        IReadOnlyList<IndicatorDescriptor> descriptors,
        PluginIndicatorSettings settings)
    {
        _settings = settings;
        Title = "指标插件";
        Width = 640;
        Height = 620;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;

        var panel = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
        };
        panel.Children.Add(new TextBlock
        {
            Text = "指标插件",
            FontSize = UiTokens.Fonts.Section,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.Text,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "导入的 F# 插件在此启用并设置参数；内置指标使用“指标参数…”编辑。",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
        });

        var custom = descriptors
            .Where(descriptor => !descriptor.Id.StartsWith("builtin.", StringComparison.Ordinal))
            .OrderBy(descriptor => descriptor.Name, StringComparer.Ordinal)
            .ToArray();
        if (custom.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "尚未安装用户指标插件。可通过指标菜单的“导入指标源码…”安装。",
                Foreground = AppTheme.Muted,
                Margin = new Thickness(0, 18, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            foreach (var descriptor in custom)
            {
                panel.Children.Add(BuildPluginCard(descriptor, settings));
            }
        }

        var reset = new Button { Content = "恢复默认", Width = 88 };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        var apply = new Button { Content = "应用", Width = 72, IsDefault = true };
        reset.Click += (_, _) => FillDefaults();
        cancel.Click += (_, _) => CloseWithResult(null);
        apply.Click += (_, _) => CloseWithResult(
            new PluginManagerResult(ReadSettings(), _removed.ToArray()));
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { reset, cancel, apply },
        });

        Content = new ScrollViewer
        {
            Content = panel,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Closed += (_, _) => _result.TrySetResult(null);
    }

    public static Task<PluginManagerResult?> ShowAsync(
        Window owner,
        IReadOnlyList<IndicatorDescriptor> descriptors,
        PluginIndicatorSettings settings)
    {
        var dialog = new PluginManagerWindow(descriptors, settings);
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }

    private Control BuildPluginCard(
        IndicatorDescriptor descriptor,
        PluginIndicatorSettings settings)
    {
        var config = settings.Find(descriptor.Id);
        var enabled = new CheckBox
        {
            Content = descriptor.Name,
            IsChecked = config?.Enabled ?? false,
            FontWeight = FontWeight.SemiBold,
            FontSize = UiTokens.Fonts.Body,
            Foreground = AppTheme.Text,
        };
        var remove = new Button
        {
            Content = "卸载",
            FontSize = UiTokens.Fonts.Caption,
            Height = 24,
            Padding = new Thickness(10, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(enabled);
        header.Children.Add(remove);
        Grid.SetColumn(remove, 1);
        var card = new StackPanel { Spacing = 6 };
        card.Children.Add(header);
        remove.Click += (_, _) =>
        {
            if (!_removed.Add(descriptor.Id)) return;
            enabled.IsChecked = false;
            enabled.IsEnabled = false;
            remove.Content = "已标记删除";
            remove.IsEnabled = false;
        };
        card.Children.Add(new TextBlock
        {
            Text = $"{descriptor.Id} · {descriptor.Version}",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
        });
        var parameterEditors =
            new List<(IndicatorParameterDescriptor Parameter, Control Control)>();
        foreach (var parameter in descriptor.Parameters)
        {
            var value = config is not null
                        && config.Parameters.TryGetValue(parameter.Id, out var configured)
                ? configured
                : parameter.Default;
            var control = BuildParameterControl(parameter, value);
            parameterEditors.Add((parameter, control));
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
            card.Children.Add(row);
        }
        if (descriptor.Parameters.Length == 0)
        {
            card.Children.Add(new TextBlock
            {
                Text = "该插件没有可调参数。",
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
            });
        }
        var outputEditors =
            new List<(IndicatorOutputDescriptor Output, CheckBox Visible, TextBox Pane, TextBox Color)>();
        if (descriptor.Outputs.Length > 0)
        {
            card.Children.Add(new TextBlock
            {
                Text = "输出 · 面板 · 颜色（颜色留空使用 descriptor）",
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
                Margin = new Thickness(0, 4, 0, 0),
            });
            foreach (var output in descriptor.Outputs)
            {
                var configured = config is not null
                                 && config.Outputs.TryGetValue(output.Id, out var outputConfig)
                    ? outputConfig
                    : null;
                var visible = new CheckBox
                {
                    Content = output.Title,
                    IsChecked = configured?.Visible ?? true,
                    FontSize = UiTokens.Fonts.Caption,
                    Foreground = AppTheme.Text,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var pane = new TextBox
                {
                    Text = configured?.Pane ?? "",
                    PlaceholderText = output.Pane,
                    FontSize = UiTokens.Fonts.Caption,
                    Height = 24,
                    Margin = new Thickness(6, 0, 4, 0),
                };
                var color = new TextBox
                {
                    Text = configured?.Color ?? "",
                    PlaceholderText = "颜色(可选)",
                    FontSize = UiTokens.Fonts.Caption,
                    Height = 24,
                };
                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,110,100"),
                    Margin = new Thickness(0, 1, 0, 1),
                };
                row.Children.Add(visible);
                row.Children.Add(pane);
                row.Children.Add(color);
                Grid.SetColumn(pane, 1);
                Grid.SetColumn(color, 2);
                card.Children.Add(row);
                outputEditors.Add((output, visible, pane, color));
            }
        }
        var border = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 9),
            Child = card,
        };
        _editors.Add(new PluginEditor(descriptor, enabled, parameterEditors, outputEditors));
        return border;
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
        var decimals = parameter.Kind == IndicatorParameterKind.Float ? 3 : 0;
        return new NumericUpDown
        {
            Minimum = (decimal)parameter.Min,
            Maximum = (decimal)parameter.Max,
            Increment = parameter.Step > 0 ? (decimal)parameter.Step : 1m,
            Value = (decimal)value,
            FormatString = decimals == 0 ? "0" : "0.###",
            Width = 150,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
    }

    private PluginIndicatorSettings ReadSettings()
    {
        var result = _settings;
        foreach (var editor in _editors)
        {
            var parameters = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (parameter, control) in editor.Parameters)
            {
                parameters[parameter.Id] = control switch
                {
                    CheckBox checkBox => checkBox.IsChecked == true ? 1 : 0,
                    NumericUpDown numeric => (double)(numeric.Value ?? (decimal)parameter.Default),
                    _ => parameter.Default,
                };
            }
            var outputs = new Dictionary<string, PluginOutputConfig>(StringComparer.Ordinal);
            foreach (var (output, visible, pane, color) in editor.Outputs)
            {
                outputs[output.Id] = new PluginOutputConfig
                {
                    Visible = visible.IsChecked == true,
                    Pane = string.IsNullOrWhiteSpace(pane.Text) ? null : pane.Text,
                    Color = string.IsNullOrWhiteSpace(color.Text) ? null : color.Text,
                };
            }
            result = result.WithPlugin(
                editor.Descriptor,
                editor.Enabled.IsChecked == true,
                parameters,
                outputs);
        }
        return result.Normalized();
    }

    private void FillDefaults()
    {
        foreach (var editor in _editors)
        {
            foreach (var (parameter, control) in editor.Parameters)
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
            foreach (var (_, visible, pane, color) in editor.Outputs)
            {
                visible.IsChecked = true;
                pane.Text = "";
                color.Text = "";
            }
        }
    }

    private void CloseWithResult(PluginManagerResult? value)
    {
        _result.TrySetResult(value);
        Close();
    }
}
