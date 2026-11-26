using Avalonia.Controls;
using TqSdk.Layout;

namespace TqSdk.Desktop;

/// <summary>
/// 主交易页外层布局的组件工厂。四个初始 panel 使用 XAML 预构建控件，
/// 后续切分产生的新 panel 由 WorkspaceComponentFactory 创建独立内容，
/// 避免把同一个预构建控件挂到两个 panel 上。
/// </summary>
internal sealed class MainPagePanelFactory(
    Control watchlist,
    Control chart,
    Control rightRail,
    Control tradePanel,
    WorkspaceComponentFactory components) : IPanelComponentFactory
{
    private readonly HashSet<Control> _issued = [];

    public Control Create(PanelLayoutNode panel)
    {
        // 预构建控件只能发给初始 panel 一次。浮动/停靠会把控件搬到别的 panel，
        // 原 id 的空 slot 再次添加同类型组件时必须新建，否则会重复挂载。
        if (panel.Id == "watchlist" && panel.Component == "watchlist" && _issued.Add(watchlist))
            return watchlist;
        if (panel.Id == "chart" && panel.Component == "chart" && _issued.Add(chart))
            return chart;
        if (panel.Id == "right" && panel.Component == "right" && _issued.Add(rightRail))
            return rightRail;
        if (panel.Id == "trade" && panel.Component == "trade" && _issued.Add(tradePanel))
            return tradePanel;
        return components.CreateComponentContent(panel.Component);
    }

    public void Dispose(PanelLayoutNode panel, Control control)
    {
        _ = panel;
        _ = control;
    }
}
