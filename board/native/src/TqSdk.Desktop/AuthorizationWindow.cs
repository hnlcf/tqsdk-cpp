using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>本地敏感操作授权码输入；不是 CTP/TQ 登录密码，摘要只存在加密保险箱。</summary>
internal sealed class AuthorizationWindow : Window
{
    private readonly TaskCompletionSource<bool> _result = new();

    private AuthorizationWindow(
        AccountWorkspace workspace,
        string accountId,
        string action)
    {
        Title = "本地二次授权";
        Width = 430;
        Height = 225;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Surface;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        var code = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = "输入账户本地授权码",
            Height = 30,
            Background = AppTheme.Input,
            Foreground = AppTheme.Text,
            BorderBrush = AppTheme.Border,
        };
        var error = new TextBlock
        {
            Foreground = AppTheme.Up,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 20,
        };
        var confirm = new Button
        {
            Content = "授权",
            Width = 88,
            IsDefault = false,
        };
        var cancel = new Button { Content = "取消", Width = 76, IsCancel = true, IsDefault = true };
        void Finish(bool value)
        {
            _result.TrySetResult(value);
            Close();
        }
        void Submit()
        {
            try
            {
                if (workspace.VerifyAuthorizationCode(accountId, code.Text ?? ""))
                {
                    Finish(true);
                    return;
                }
                error.Text = "授权码错误";
                code.SelectAll();
                code.Focus();
            }
            catch (Exception exception)
            {
                error.Text = "授权校验失败: " + exception.Message;
            }
        }
        confirm.Click += (_, _) => Submit();
        cancel.Click += (_, _) => Finish(false);
        code.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) Submit();
        };
        Closed += (_, _) => _result.TrySetResult(false);
        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = action + "需要本地二次授权",
                    FontSize = UiTokens.Fonts.Subtitle,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = AppTheme.Text,
                },
                code,
                error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, confirm },
                },
            },
        };
        Opened += (_, _) => code.Focus();
    }

    public static Task<bool> ShowAsync(
        Window owner,
        AccountWorkspace workspace,
        string accountId,
        string action)
    {
        if (!workspace.HasAuthorizationCode(accountId)) return Task.FromResult(true);
        var dialog = new AuthorizationWindow(workspace, accountId, action);
        _ = dialog.ShowDialog(owner);
        return dialog._result.Task;
    }
}
