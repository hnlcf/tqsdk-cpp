using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Cache;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>本地行情缓存管理：查看规模与清理 SQLite 缓存。</summary>
internal sealed class CacheManagerWindow : Window
{
    private readonly LocalMarketCache _cache;
    private readonly TextBlock _path = new() { Foreground = AppTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stats = new() { Foreground = AppTheme.Text };
    private readonly TextBlock _status = new() { Foreground = AppTheme.Muted };

    private CacheManagerWindow(LocalMarketCache cache)
    {
        _cache = cache;
        Title = "缓存管理";
        Width = 640;
        Height = 360;
        MinWidth = 520;
        MinHeight = 280;
        Background = AppTheme.Background;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = "本地行情缓存",
            FontSize = UiTokens.Fonts.Section,
            Foreground = AppTheme.Text,
            FontWeight = AppTheme.UiFontWeight,
        });
        root.Children.Add(_path);
        root.Children.Add(new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Child = _stats,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var refresh = Button("刷新");
        refresh.Click += async (_, _) => await RefreshAsync();
        var clear = Button("清理全部缓存");
        clear.Click += async (_, _) => await ClearAsync();
        buttons.Children.Add(refresh);
        buttons.Children.Add(clear);
        root.Children.Add(buttons);
        root.Children.Add(_status);
        Content = root;
        Loaded += async (_, _) => await RefreshAsync();
    }

    public static Task ShowAsync(Window owner, LocalMarketCache? cache)
    {
        if (cache is null)
        {
            return Task.CompletedTask;
        }
        return new CacheManagerWindow(cache).ShowDialog(owner);
    }

    private async Task RefreshAsync()
    {
        try
        {
            var stats = await _cache.GetStatsAsync().ConfigureAwait(true);
            _path.Text = _cache.DatabasePath;
            _stats.Text =
                $"合约 {stats.Instruments:N0} 条\n"
                + $"K 线 {stats.Klines:N0} 根 / {stats.KlineSeries:N0} 个序列\n"
                + $"文件 {stats.FileBytes / 1024.0 / 1024.0:F1} MB";
            _status.Text = "缓存只保存行情/目录，不保存账户或委托";
        }
        catch (Exception exception)
        {
            _status.Text = "读取缓存失败: " + exception.Message;
        }
    }

    private async Task ClearAsync()
    {
        try
        {
            await _cache.ClearAsync().ConfigureAwait(true);
            await RefreshAsync();
            _status.Text = "已清理全部本地行情缓存";
        }
        catch (Exception exception)
        {
            _status.Text = "清理失败: " + exception.Message;
        }
    }

    private static Button Button(string text) => new()
    {
        Content = text,
        Height = 28,
        Padding = new Thickness(10, 0),
        Background = AppTheme.Button,
        Foreground = AppTheme.Text,
        BorderBrush = AppTheme.Border,
    };
}
