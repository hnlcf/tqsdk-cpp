using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TqSdk.Host.Contracts;
using TqSdk.IndicatorHost.Client;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>指标/策略统一插件管理：清单、签名、信任 allowlist、卸载。</summary>
internal sealed class PluginManagerWindow : Window
{
    private readonly PluginManagerService _service = new();
    private readonly TabControl _tabs = new();
    private readonly TextBlock _status = new() { Foreground = AppTheme.Muted };

    private PluginManagerWindow()
    {
        Title = "插件管理";
        Width = 980;
        Height = 640;
        MinWidth = 760;
        MinHeight = 460;
        Background = AppTheme.Background;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(10) };
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(new TextBlock
        {
            Text = "插件管理（指标 + 策略）",
            FontSize = UiTokens.Fonts.Section,
            Foreground = AppTheme.Text,
            FontWeight = AppTheme.UiFontWeight,
        });
        header.Children.Add(new TextBlock
        {
            Text = $"信任策略：{PluginTrustPolicy.DefaultPath}",
            FontSize = UiTokens.Fonts.Caption,
            Foreground = AppTheme.Muted,
        });
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var reload = Button("刷新");
        reload.Click += (_, _) => Reload();
        var reloadPolicy = Button("重载信任策略");
        reloadPolicy.Click += (_, _) =>
        {
            _service.ReloadPolicy();
            Reload();
        };
        var import = Button("导入当前页 DLL…");
        import.Click += async (_, _) => await ImportCurrentAsync();
        toolbar.Children.Add(reload);
        toolbar.Children.Add(reloadPolicy);
        toolbar.Children.Add(import);
        header.Children.Add(toolbar);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var footer = new Border
        {
            Background = AppTheme.Panel,
            Padding = new Thickness(8, 4),
            Margin = new Thickness(0, 6, 0, 0),
        };
        footer.Child = _status;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        _tabs.Items.Add(new TabItem
        {
            Header = "指标插件",
            Content = new ScrollViewer { Content = new StackPanel { Spacing = 6 } },
        });
        _tabs.Items.Add(new TabItem
        {
            Header = "策略插件",
            Content = new ScrollViewer { Content = new StackPanel { Spacing = 6 } },
        });
        root.Children.Add(_tabs);
        Content = root;
        Reload();
    }

    public static Task ShowAsync(Window owner)
    {
        var window = new PluginManagerWindow();
        return window.ShowDialog(owner);
    }

    private void Reload()
    {
        _service.ReloadPolicy();
        var policy = _service.Policy;
        _status.Text =
            $"allowUnsigned={policy.AllowUnsigned} requireManifest={policy.RequireManifest} "
            + $"requireSignature={policy.RequireSignature} trusted={policy.TrustedPlugins.Count}";
        BuildTab(0, PluginKind.Indicator);
        BuildTab(1, PluginKind.Strategy);
    }

    private async Task ImportCurrentAsync()
    {
        var kind = _tabs.SelectedIndex == 1 ? PluginKind.Strategy : PluginKind.Indicator;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = kind == PluginKind.Strategy ? "导入策略 DLL" : "导入指标 DLL",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(kind == PluginKind.Strategy ? "策略插件 DLL" : "指标插件 DLL")
                {
                    Patterns = ["*.dll"],
                },
            ],
        });
        var path = files.Select(file => file.TryGetLocalPath())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var result = kind == PluginKind.Strategy
                ? await IndicatorCompilerProcess.InstallStrategyDllAsync(path, _service.DirectoryFor(kind))
                : await IndicatorCompilerProcess.InstallDllAsync(
                    path,
                    new IndicatorCompilerOptions { PluginDirectory = _service.DirectoryFor(kind) });
            _status.Text = result.Success
                ? $"已导入{(kind == PluginKind.Strategy ? "策略" : "指标")}："
                  + (result.PluginId ?? Path.GetFileName(path))
                : "导入失败：" + (result.Error ?? result.Diagnostics.FirstOrDefault()?.Message ?? "未知错误");
        }
        catch (Exception exception)
        {
            _status.Text = "导入失败：" + exception.Message;
        }
        Reload();
    }

    private void BuildTab(int index, PluginKind kind)
    {
        if (_tabs.Items[index] is not TabItem { Content: ScrollViewer { Content: StackPanel panel } })
        {
            return;
        }
        panel.Children.Clear();
        var directory = _service.DirectoryFor(kind);
        panel.Children.Add(new TextBlock
        {
            Text = directory,
            Foreground = AppTheme.Subtle,
            FontSize = UiTokens.Fonts.Caption,
            TextWrapping = TextWrapping.Wrap,
        });
        var entries = _service.Scan(kind);
        if (entries.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "目录为空（导入插件后会出现在这里）",
                Foreground = AppTheme.Muted,
                Margin = new Thickness(0, 12),
            });
            return;
        }
        foreach (var entry in entries)
        {
            panel.Children.Add(BuildRow(entry));
        }
    }

    private Control BuildRow(PluginFileEntry entry)
    {
        var border = new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = $"{entry.PluginId ?? Path.GetFileNameWithoutExtension(entry.FileName)}"
                   + (entry.Version is null ? "" : $"  {entry.Version}"),
            Foreground = AppTheme.Text,
            FontWeight = AppTheme.UiFontWeight,
        });
        text.Children.Add(new TextBlock
        {
            Text = entry.DllPath,
            Foreground = AppTheme.Subtle,
            FontSize = UiTokens.Fonts.Caption,
            TextWrapping = TextWrapping.Wrap,
        });
        var state = entry.Allowed
            ? "允许运行"
            : "拒绝运行：" + (entry.TrustError ?? "未知原因");
        text.Children.Add(new TextBlock
        {
            Text = state
                   + $"  · 清单={(entry.HasManifest ? "有" : "无")}"
                   + $"  · 签名={(entry.HasSignature ? "有" : "无")}"
                   + $"  · sha256={entry.Sha256[..12]}…",
            Foreground = entry.Allowed ? AppTheme.Down : AppTheme.Up,
            FontSize = UiTokens.Fonts.Caption,
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var manifest = Button("生成清单");
        manifest.IsEnabled = !entry.HasManifest;
        manifest.Click += async (_, _) =>
        {
            manifest.IsEnabled = false;
            try
            {
                var result = await _service.GenerateManifestAsync(entry);
                _status.Text = result.Success
                    ? $"已生成清单：{result.PluginId ?? entry.FileName}"
                    : "生成清单失败：" + (result.Error ?? "未知错误");
            }
            catch (Exception exception)
            {
                _status.Text = "生成清单失败：" + exception.Message;
            }
            Reload();
        };
        actions.Children.Add(manifest);
        var trust = Button("信任此版本");
        trust.IsEnabled = entry.HasManifest;
        trust.Click += (_, _) =>
        {
            try
            {
                _service.Trust(entry);
                _status.Text = $"已信任 {entry.PluginId} 的当前哈希";
            }
            catch (Exception exception)
            {
                _status.Text = "信任失败：" + exception.Message;
            }
            Reload();
        };
        actions.Children.Add(trust);
        var remove = Button("卸载");
        remove.Click += (_, _) =>
        {
            _service.Remove(entry);
            _status.Text = File.Exists(entry.DllPath)
                ? $"无法删除 {entry.FileName}（可能仍被 host 占用）；关闭策略/指标页后重试"
                : $"已移除 {entry.FileName}";
            Reload();
        };
        actions.Children.Add(remove);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        border.Child = grid;
        return border;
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
