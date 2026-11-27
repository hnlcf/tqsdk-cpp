using Xunit;
using TqSdk.Layout;

namespace TqSdk.Layout.Tests;

public sealed class LayoutTests
{
    [Fact]
    public void RecursiveSplitAndCloseCollapseWork()
    {
        var page = new PageLayout
        {
            Root = new PanelLayoutNode { Id = "chart", Component = "chart", Title = "图表" },
        };
        var quote = new PanelLayoutNode { Id = "quote", Component = "quote", Title = "行情" };
        LayoutOperations.Split(page, "chart", SplitOrientation.Horizontal, quote, 0.3);
        var split = Assert.IsType<SplitLayoutNode>(page.Root);
        Assert.Equal(2, split.Children.Count);
        Assert.Equal(2, page.Panels().Count());

        var tape = new PanelLayoutNode { Id = "tape", Component = "tape", Title = "分笔" };
        LayoutOperations.Split(page, "quote", SplitOrientation.Vertical, tape, 0.5);
        Assert.Equal(3, page.Panels().Count());

        Assert.True(LayoutOperations.Close(page, "tape"));
        Assert.Equal(2, page.Panels().Count());
        Assert.NotNull(page.FindPanel("quote"));
    }

    [Fact]
    public void JsonRoundTripPreservesTreeAndWeights()
    {
        var page = new PageLayout
        {
            Root = new SplitLayoutNode
            {
                Orientation = SplitOrientation.Vertical,
                Children =
                {
                    new LayoutChild
                    {
                        Node = new PanelLayoutNode { Id = "quote", Component = "quote", Title = "行情" },
                        Weight = 0.25,
                    },
                    new LayoutChild
                    {
                        Node = new PanelLayoutNode { Id = "ticket", Component = "ticket", Title = "下单" },
                        Weight = 0.75,
                    },
                },
            },
        };

        var json = page.ToJson();
        var restored = PageLayout.FromJson(json);

        Assert.NotNull(restored);
        var split = Assert.IsType<SplitLayoutNode>(restored!.Root);
        Assert.Equal(SplitOrientation.Vertical, split.Orientation);
        Assert.Equal(0.25, split.Children[0].Weight);
        Assert.Equal("ticket", split.Children[1].Node.Id);
    }

    [Fact]
    public void FloatingNodesRoundTripForCrossPageMove()
    {
        var page = new PageLayout
        {
            Root = new PanelLayoutNode { Id = "quote", Component = "quote", Title = "行情" },
            Floating =
            [
                new PanelLayoutNode
                {
                    Id = "moved-chart",
                    Component = "chart",
                    Title = "图表",
                },
            ],
        };

        var restored = PageLayout.FromJson(page.ToJson());

        Assert.NotNull(restored);
        var floating = Assert.Single(restored!.Floating);
        Assert.Equal("moved-chart", floating.Id);
        Assert.Equal("chart", floating.Component);
        Assert.Equal("图表", floating.Title);
    }

    [Fact]
    public void WeightNormalizationKeepsRatio()
    {
        var split = new SplitLayoutNode
        {
            Children =
            {
                new LayoutChild { Weight = 2 },
                new LayoutChild { Weight = 2 },
                new LayoutChild { Weight = 4 },
            },
        };
        LayoutOperations.Normalize(split);
        Assert.Equal(0.25, split.Children[0].Weight);
        Assert.Equal(0.25, split.Children[1].Weight);
        Assert.Equal(0.5, split.Children[2].Weight);
    }

    [Fact]
    public void SplitSubtreeCollapsedStateRoundTrips()
    {
        var page = new PageLayout
        {
            Id = "main-trade-v3",
            Root = new SplitLayoutNode
            {
                Id = "trade-bottom",
                Orientation = SplitOrientation.Horizontal,
                Collapsed = true,
                Children =
                {
                    new LayoutChild { Node = new PanelLayoutNode { Id = "trade", Component = "trade" } },
                    new LayoutChild { Node = new PanelLayoutNode { Id = "ticket", Component = "order-ticket" } },
                },
            },
        };

        var restored = PageLayout.FromJson(page.ToJson());
        var split = Assert.IsType<SplitLayoutNode>(restored!.Root);
        Assert.True(split.Collapsed);
        Assert.Same(split, restored.FindNode("trade-bottom"));
        Assert.Equal("trade", restored.FindPanel("trade")?.Id);
    }
}
