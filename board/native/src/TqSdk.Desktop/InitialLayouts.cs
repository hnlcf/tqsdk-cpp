using TqSdk.Layout;
using TqSdk.Ui;

namespace TqSdk.Desktop;

/// <summary>
/// 客户端首次启动（无本地布局文件）时使用的页面结构。
/// 只描述面板树与初始比例；视觉样式见 TqSdk.Ui.UiTokens。
/// </summary>
internal static class InitialLayouts
{
    public static PageLayout MainTradePage() => new()
    {
        Id = UiTokens.Layout.MainTradePageId,
        Name = "交易首页",
        Root = new SplitLayoutNode
        {
            Orientation = SplitOrientation.Horizontal,
            Children =
            {
                new LayoutChild { Node = Panel("watchlist", "watchlist", "自选"), Weight = 0.20 },
                new LayoutChild
                {
                    Node = new SplitLayoutNode
                    {
                        Orientation = SplitOrientation.Vertical,
                        Children =
                        {
                            new LayoutChild
                            {
                                Node = new SplitLayoutNode
                                {
                                    Orientation = SplitOrientation.Horizontal,
                                    Children =
                                    {
                                        new LayoutChild { Node = Panel("chart", "chart", "图表"), Weight = 0.72 },
                                        new LayoutChild
                                        {
                                            Node = new SplitLayoutNode
                                            {
                                                Orientation = SplitOrientation.Vertical,
                                                Children =
                                                {
                                                    new LayoutChild { Node = Panel("quote-main", "quote", "行情信息"), Weight = 0.34 },
                                                    new LayoutChild { Node = Panel("book-main", "order-book", "盘口"), Weight = 0.36 },
                                                    new LayoutChild { Node = Panel("tape-main", "tape", "分笔成交"), Weight = 0.30 },
                                                },
                                            },
                                            Weight = 0.28,
                                        },
                                    },
                                },
                                Weight = 0.72,
                            },
                            new LayoutChild
                            {
                                Node = new SplitLayoutNode
                                {
                                    Id = "trade-bottom",
                                    Orientation = SplitOrientation.Horizontal,
                                    Children =
                                    {
                                        new LayoutChild { Node = Panel("trade", "trade", "交易面板"), Weight = 0.72 },
                                        new LayoutChild { Node = Panel("ticket-main", "order-ticket", "三键下单"), Weight = 0.28 },
                                    },
                                },
                                Weight = 0.28,
                            },
                        },
                    },
                    Weight = 0.80,
                },
            },
        },
    };

    public static PageLayout TradeRightPage() => new()
    {
        Id = UiTokens.Layout.TradeRightPageId,
        Name = "交易右栏",
        Root = new SplitLayoutNode
        {
            Orientation = SplitOrientation.Vertical,
            Children =
            {
                new LayoutChild { Node = Panel("quote", "quote", "行情信息"), Weight = 0.24 },
                new LayoutChild { Node = Panel("tape", "tape", "分笔成交"), Weight = 0.18 },
                new LayoutChild { Node = Panel("book", "order-book", "盘口"), Weight = 0.31 },
                new LayoutChild { Node = Panel("ticket", "order-ticket", "三键下单"), Weight = 0.27 },
            },
        },
    };

    public static PageLayout StrategyPage() => new()
    {
        Id = "strategy-workbench",
        Name = "策略工作台",
        Root = new SplitLayoutNode
        {
            Orientation = SplitOrientation.Horizontal,
            Children =
            {
                new LayoutChild
                {
                    Node = Panel("strategy-list", "strategy-list", "策略列表"),
                    Weight = 0.27,
                },
                new LayoutChild
                {
                    Node = new SplitLayoutNode
                    {
                        Orientation = SplitOrientation.Vertical,
                        Children =
                        {
                            new LayoutChild
                            {
                                Node = Panel("strategy-chart", "strategy-chart", "策略 K 线"),
                                Weight = 0.55,
                            },
                            new LayoutChild
                            {
                                Node = Panel("strategy-monitor", "strategy-monitor", "运行监控"),
                                Weight = 0.45,
                            },
                        },
                    },
                    Weight = 0.73,
                },
            },
        },
    };

    private static PanelLayoutNode Panel(string id, string component, string title) => new()
    {
        Id = id,
        Component = component,
        Title = title,
    };
}
