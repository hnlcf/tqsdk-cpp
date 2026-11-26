using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TqSdk.Desktop;

internal sealed class TextPromptWindow : Window
{
    private readonly TextBox _input;
    private readonly TaskCompletionSource<string?> _result = new();

    private TextPromptWindow(string title, string initialValue)
    {
        Title = title;
        Width = 360;
        Height = 168;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        _input = new TextBox
        {
            Text = initialValue,
            Margin = new Thickness(0, 0, 0, 12),
            FontSize = UiTokens.Fonts.Body,
        };
        var ok = new Button { Content = "确定", Width = 72, IsDefault = true };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        ok.Click += (_, _) => CloseWithResult(_input.Text);
        cancel.Click += (_, _) => CloseWithResult(null);
        Closed += (_, _) => _result.TrySetResult(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold },
                _input,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, ok },
                },
            },
        };
    }

    public static Task<string?> ShowAsync(Window owner, string title, string initialValue)
    {
        var dialog = new TextPromptWindow(title, initialValue);
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }

    private void CloseWithResult(string? value)
    {
        _result.TrySetResult(string.IsNullOrWhiteSpace(value) ? null : value.Trim());
        Close();
    }
}
