using Avalonia.Controls;

namespace TqSdk.Desktop;

/// <summary>
/// 独立的自定义页面窗口；实际布局编辑器是 <see cref="WorkspaceView"/>，
/// 主窗口“自定义布局”标签复用同一个控件，避免两套 Dock 逻辑。
/// </summary>
public partial class WorkspaceWindow : Window
{
    public WorkspaceWindow()
        : this(WorkspaceView.CreateDesignContext())
    {
    }

    internal WorkspaceWindow(WorkspaceContext context)
    {
        InitializeComponent();
        Host.Content = new WorkspaceView(context);
    }
}
