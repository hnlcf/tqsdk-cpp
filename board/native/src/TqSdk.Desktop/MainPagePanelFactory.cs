using Avalonia.Controls;
using TqSdk.Layout;

namespace TqSdk.Desktop;

/// <summary>
/// 主交易页外层布局的组件工厂。组件是 XAML 中已构建好的四个面板，
/// 由 PanelLayoutView 重新挂入递归 Split 树，避免重写已有图表/交易逻辑。
/// </summary>
internal sealed class MainPagePanelFactory(
    Control watchlist,
    Control chart,
    Control rightRail,
    Control tradePanel) : IPanelComponentFactory
{
    public Control Create(PanelLayoutNode panel) => panel.Component switch
    {
        "watchlist" => watchlist,
        "chart" => chart,
        "right" => rightRail,
        "trade" => tradePanel,
        _ => chart,
    };

    public void Dispose(PanelLayoutNode panel, Control control)
    {
        _ = panel;
        _ = control;
    }
}
