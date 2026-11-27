using TqSdk.Table;
using Xunit;

namespace TqSdk.Table.Tests;

public sealed class TableRowReorderMathTests
{
    [Fact]
    public void MoveDownUsesPostRemovalIndex()
    {
        // [A,B,C,D] 把 A 拖到 C 下半部分 -> [B,C,A,D]
        Assert.Equal(2, TableRowReorderMath.InsertIndex(0, 2, dropAfter: true, count: 4));
    }

    [Fact]
    public void MoveUpInsertsBeforeTarget()
    {
        // [A,B,C,D] 把 D 拖到 B 上半部分 -> [A,D,B,C]
        Assert.Equal(1, TableRowReorderMath.InsertIndex(3, 1, dropAfter: false, count: 4));
    }

    [Fact]
    public void DropOnSelfOrInvalidIndexIsIgnored()
    {
        Assert.Equal(-1, TableRowReorderMath.InsertIndex(1, 1, dropAfter: false, count: 4));
        Assert.Equal(-1, TableRowReorderMath.InsertIndex(-1, 2, dropAfter: false, count: 4));
        Assert.Equal(-1, TableRowReorderMath.InsertIndex(0, 4, dropAfter: false, count: 4));
        Assert.Equal(-1, TableRowReorderMath.InsertIndex(0, 1, dropAfter: false, count: 0));
    }

    [Fact]
    public void DropAfterLastClampsToEnd()
    {
        Assert.Equal(2, TableRowReorderMath.InsertIndex(0, 2, dropAfter: true, count: 3));
        Assert.Equal(0, TableRowReorderMath.InsertIndex(0, 1, dropAfter: false, count: 3));
    }
}
