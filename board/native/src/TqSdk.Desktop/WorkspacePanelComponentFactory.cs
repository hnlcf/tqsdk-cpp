using Avalonia.Controls;
using TqSdk.Layout;

namespace TqSdk.Desktop;

/// <summary>
/// 把原 WorkspaceDockFactory 的组件内容适配到自研 PanelLayoutView。
/// 组件仍由 WorkspaceDockFactory 的定时刷新统一驱动。
/// </summary>
internal sealed class WorkspacePanelComponentFactory(WorkspaceDockFactory inner) : IPanelComponentFactory
{
    public Control Create(PanelLayoutNode panel) => inner.CreateComponentContent(panel.Component);

    public void Dispose(PanelLayoutNode panel, Control control)
    {
        _ = panel;
        _ = control;
        // WorkspaceDockFactory 的刷新列表在页面生命周期内保留；
        // 关闭/浮动后不再显示，旧控件由 GC 回收。
    }

    public void Refresh() => inner.RefreshCharts();
}
