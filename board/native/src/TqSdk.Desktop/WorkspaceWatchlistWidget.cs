using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 自定义页/旧 Dock 工作区中的自选组件。数据、标签页和列偏好与主窗口共用
/// WatchlistManager，因此任一标签页或合约变更都会同步到所有自选组件。
/// </summary>
internal sealed class WorkspaceWatchlistWidget : WatchlistView
{
    public WorkspaceWatchlistWidget(WorkspaceContext context)
        : base(
            context.Watchlists,
            context.ResolveSymbol,
            context.SearchSymbols,
            context.OpenSymbol,
            context.QuoteLookup)
    {
    }
}
