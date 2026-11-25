using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TqSdk.WorkspaceSpike;

public partial class MainWindow : Window
{
    private readonly WorkspaceSpikeFactory _factory = new();

    public MainWindow()
    {
        InitializeComponent();
        Dock.Factory = _factory;
        Dock.Layout = _factory.CreateLayout();
        Dock.InitializeFactory = true;
        Dock.InitializeLayout = true;
    }

    private void OnAddWidgetClick(object? sender, RoutedEventArgs e)
    {
        _factory.AddChartDocument();
        StatusText.Text = "已添加组件：图表";
    }

    private void OnSaveLayoutClick(object? sender, RoutedEventArgs e)
    {
        WorkspaceSpikeStore.Save(Dock.Layout);
        StatusText.Text = "布局已保存到 /tmp/tqsdk_workspace_spike.json";
    }

    private void OnLoadLayoutClick(object? sender, RoutedEventArgs e)
    {
        var layout = WorkspaceSpikeStore.Load();
        if (layout is null)
        {
            StatusText.Text = "没有可加载的布局";
            return;
        }
        Dock.Layout = layout;
        Dock.Factory?.InitLayout(layout);
        StatusText.Text = "布局已恢复";
    }

    private void OnResetLayoutClick(object? sender, RoutedEventArgs e)
    {
        Dock.Layout = _factory.CreateLayout();
        Dock.Factory?.InitLayout(Dock.Layout!);
        StatusText.Text = "已恢复默认布局";
    }
}
