namespace TqSdk.Desktop.Tests;

public sealed class WorkspaceTabReorderTests
{
    [Fact]
    public void MovingFirstCustomTabToEnd()
    {
        // 3 个静态标签 + 4 个自定义标签（下标 3..6）。
        Assert.Equal(6, WorkspaceTabReorder.Resolve(current: 3, insertIndex: 7, first: 3, last: 6));
    }

    [Fact]
    public void MovingLastCustomTabToFront()
    {
        Assert.Equal(3, WorkspaceTabReorder.Resolve(current: 6, insertIndex: 3, first: 3, last: 6));
    }

    [Fact]
    public void DroppingAtSamePositionIsNoOp()
    {
        Assert.Null(WorkspaceTabReorder.Resolve(current: 4, insertIndex: 4, first: 3, last: 6));
        Assert.Null(WorkspaceTabReorder.Resolve(current: 4, insertIndex: 5, first: 3, last: 6));
    }

    [Fact]
    public void ClampsToCustomBlock()
    {
        Assert.Equal(3, WorkspaceTabReorder.Resolve(current: 5, insertIndex: 0, first: 3, last: 6));
        Assert.Equal(6, WorkspaceTabReorder.Resolve(current: 3, insertIndex: 99, first: 3, last: 6));
    }

    [Fact]
    public void RejectsStaticTabsAndEmptyBlock()
    {
        Assert.Null(WorkspaceTabReorder.Resolve(current: 1, insertIndex: 3, first: 3, last: 6));
        Assert.Null(WorkspaceTabReorder.Resolve(current: 3, insertIndex: 3, first: 3, last: 2));
    }
}
