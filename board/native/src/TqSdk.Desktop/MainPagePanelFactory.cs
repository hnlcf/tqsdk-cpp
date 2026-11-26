using Avalonia.Controls;
using TqSdk.Layout;

namespace TqSdk.Desktop;

/// <summary>
/// 主交易页外层布局的组件工厂。四个初始 panel 使用 XAML 预构建控件，
/// 后续切分产生的新 panel 由 WorkspaceDockFactory 创建独立内容，
/// 避免把同一个预构建控件挂到两个 panel 上。
/// </summary>
internal sealed class MainPagePanelFactory(
    Control watchlist,
    Control chart,
    Control rightRail,
    Control tradePanel,
    WorkspaceDockFactory components) : IPanelComponentFactory
{
    public Control Create(PanelLayoutNode panel) => panel.Id switch
    {
        "watchlist" => watchlist,
        "chart" => chart,
        "right" => rightRail,
        "trade" => tradePanel,
        _ => components.CreateComponentContent(panel.Component),
    };

    public void Dispose(PanelLayoutNode panel, Control control)
    {
        _ = panel;
        _ = control;
    }
}
