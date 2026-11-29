using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>轻量二次确认窗口；危险操作默认不聚焦确认按钮。</summary>
internal sealed class ConfirmWindow : Window
{
    private readonly TaskCompletionSource<bool> _result = new();

    private ConfirmWindow(string title, string message, string confirmText)
    {
        Title = title;
        Width = 420;
        Height = 190;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        var confirm = new Button
        {
            Content = confirmText,
            Width = 88,
            IsDefault = false,
        };
        confirm.Classes.Add("combo-buy");
        var cancel = new Button { Content = "取消", Width = 76, IsCancel = true, IsDefault = true };
        confirm.Click += (_, _) =>
        {
            _result.TrySetResult(true);
            Close();
        };
        cancel.Click += (_, _) =>
        {
            _result.TrySetResult(false);
            Close();
        };
        Closed += (_, _) => _result.TrySetResult(false);
        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = title,
                    FontSize = UiTokens.Fonts.Subtitle,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = AppTheme.Text,
                },
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = AppTheme.Muted,
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, confirm },
                },
            },
        };
    }

    public static Task<bool> ShowAsync(
        Window owner,
        string title,
        string message,
        string confirmText = "删除")
    {
        var dialog = new ConfirmWindow(title, message, confirmText);
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }
}
