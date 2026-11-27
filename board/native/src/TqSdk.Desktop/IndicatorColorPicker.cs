using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>
/// 指标输出颜色按钮：显示当前颜色/默认状态，点击打开经典色板和 HEX 自定义输入。
/// </summary>
internal sealed class IndicatorColorPicker : Button
{
    private readonly Border _swatch;
    private readonly TextBlock _label;
    private readonly Flyout _flyout;
    private readonly TextBox _hexInput;
    private readonly Border _hexPreview;
    private readonly TextBlock _error;
    private readonly string _fallbackHex;
    private string? _hexValue;

    public IndicatorColorPicker(string? value, string? fallbackHex)
    {
        _fallbackHex = NormalizeHex(fallbackHex)
                       ?? UiTokens.Dark.Accent;
        Height = 24;
        Padding = new Thickness(5, 0);
        HorizontalContentAlignment = HorizontalAlignment.Left;
        Background = AppTheme.Input;
        BorderBrush = AppTheme.Border;
        BorderThickness = new Thickness(1);

        _swatch = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(3),
            BorderBrush = AppTheme.BorderStrong,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _label = new TextBlock
        {
            Width = 64,
            Margin = new Thickness(5, 0, 2, 0),
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Text,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            Children =
            {
                _swatch,
                _label,
                new TextBlock
                {
                    Text = "▾",
                    FontSize = UiTokens.Fonts.Caption,
                    Foreground = AppTheme.Muted,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };

        var content = new StackPanel
        {
            Width = 248,
            Spacing = 8,
            Margin = new Thickness(10),
        };
        content.Children.Add(new TextBlock
        {
            Text = "常用颜色",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
        });
        var palette = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
        };
        foreach (var token in UiTokens.Indicators.Palette)
        {
            var swatch = new Button
            {
                Width = 26,
                Height = 26,
                MinWidth = 26,
                MinHeight = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(2),
                BorderThickness = new Thickness(1),
                BorderBrush = AppTheme.BorderStrong,
                Background = new SolidColorBrush(Color.Parse(token.Hex)),
            };
            ToolTip.SetTip(swatch, $"{token.Name} {token.Hex}");
            swatch.Click += (_, _) => Commit(token.Hex);
            palette.Children.Add(swatch);
        }
        content.Children.Add(palette);

        var useDefault = new Button
        {
            Content = "使用默认颜色",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = UiTokens.Fonts.Caption,
            Height = 26,
        };
        useDefault.Click += (_, _) => Commit(null);
        content.Children.Add(useDefault);

        content.Children.Add(new TextBlock
        {
            Text = "自定义 HEX",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
            Margin = new Thickness(0, 2, 0, 0),
        });
        var customRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,32"),
        };
        _hexInput = new TextBox
        {
            Height = 26,
            FontSize = UiTokens.Fonts.Caption,
            PlaceholderText = "#RRGGBB",
        };
        _hexInput.TextChanged += (_, _) => UpdateHexPreview();
        _hexPreview = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(3),
            BorderBrush = AppTheme.BorderStrong,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(6, 0, 0, 0),
            Background = AppTheme.Input,
            VerticalAlignment = VerticalAlignment.Center,
        };
        customRow.Children.Add(_hexInput);
        customRow.Children.Add(_hexPreview);
        Grid.SetColumn(_hexPreview, 1);
        content.Children.Add(customRow);
        _error = new TextBlock
        {
            Text = "请输入 #RRGGBB 格式",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Up,
            IsVisible = false,
        };
        content.Children.Add(_error);
        var applyCustom = new Button
        {
            Content = "应用自定义颜色",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 26,
            FontSize = UiTokens.Fonts.Caption,
        };
        applyCustom.Click += (_, _) =>
        {
            var normalized = NormalizeHex(_hexInput.Text);
            if (normalized is null)
            {
                _error.IsVisible = true;
                _hexInput.BorderBrush = AppTheme.Up;
                return;
            }
            Commit(normalized);
        };
        content.Children.Add(applyCustom);

        _flyout = new Flyout { Content = content };
        Flyout = _flyout;
        SetValueCore(value);
    }

    /// <summary>当前覆盖色；null 表示使用 descriptor/主题默认色。</summary>
    public string? HexValue => _hexValue;

    /// <summary>把所有颜色恢复为默认，不关闭弹层。</summary>
    public void ResetToDefault() => SetValueCore(null);

    internal static string? NormalizeHex(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.StartsWith('#')) value = value[1..];
        if (value.Length != 6 || !value.All(Uri.IsHexDigit)) return null;
        return "#" + value.ToUpperInvariant();
    }

    private void Commit(string? hex)
    {
        if (hex is not null && NormalizeHex(hex) is null) return;
        SetValueCore(hex);
        _flyout.Hide();
    }

    private void SetValueCore(string? hex)
    {
        _hexValue = hex is null ? null : NormalizeHex(hex);
        var displayHex = _hexValue ?? _fallbackHex;
        _swatch.Background = new SolidColorBrush(Color.Parse(displayHex));
        _label.Text = _hexValue ?? "默认";
        ToolTip.SetTip(
            this,
            _hexValue is null ? $"默认颜色 {_fallbackHex}" : $"当前颜色 {_hexValue}");
        if (_hexInput is not null)
        {
            _hexInput.Text = _hexValue ?? "";
            _hexInput.BorderBrush = AppTheme.Border;
            _error.IsVisible = false;
            UpdateHexPreview();
        }
    }

    private void UpdateHexPreview()
    {
        var normalized = NormalizeHex(_hexInput.Text);
        if (normalized is null)
        {
            _hexPreview.Background = AppTheme.Input;
            _error.IsVisible = !string.IsNullOrWhiteSpace(_hexInput.Text);
            _hexInput.BorderBrush = _error.IsVisible ? AppTheme.Up : AppTheme.Border;
            return;
        }
        _hexPreview.Background = new SolidColorBrush(Color.Parse(normalized));
        _error.IsVisible = false;
        _hexInput.BorderBrush = AppTheme.Border;
    }
}
