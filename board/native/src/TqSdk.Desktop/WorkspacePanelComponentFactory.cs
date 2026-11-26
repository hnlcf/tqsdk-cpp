using Avalonia.Controls;
using TqSdk.Layout;

namespace TqSdk.Desktop;

/// <summary>
/// 把组件工厂的组件内容适配到自研 PanelLayoutView。
/// 组件仍由 WorkspaceComponentFactory 的定时刷新统一驱动。
/// </summary>
internal sealed class WorkspacePanelComponentFactory(WorkspaceComponentFactory inner) : IPanelComponentFactory
{
    public Control Create(PanelLayoutNode panel) => inner.CreateComponentContent(panel.Component);

    public void Dispose(PanelLayoutNode panel, Control control)
    {
        _ = panel;
        _ = control;
        // WorkspaceComponentFactory 的刷新列表在页面生命周期内保留；
        // 关闭/浮动后不再显示，旧控件由 GC 回收。
    }

    public void Refresh() => inner.RefreshCharts();
}
