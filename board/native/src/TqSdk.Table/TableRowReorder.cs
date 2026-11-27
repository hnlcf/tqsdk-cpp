namespace TqSdk.Table;

/// <summary>行拖动放下后的目标位置；InsertIndex 是“先移除源行再插入”的下标。</summary>
public sealed class TableRowReorderEventArgs<T>(T row, int insertIndex) : EventArgs
{
    public T Row { get; } = row;
    public int InsertIndex { get; } = insertIndex;
}

public static class TableRowReorderMath
{
    /// <summary>
    /// 计算稳定重排下标。sourceIndex/targetIndex 是当前列表下标，
    /// dropAfter 表示落点在目标行下半部分。返回 -1 表示无需移动。
    /// </summary>
    public static int InsertIndex(int sourceIndex, int targetIndex, bool dropAfter, int count)
    {
        if (count <= 0
            || sourceIndex < 0
            || targetIndex < 0
            || sourceIndex >= count
            || targetIndex >= count
            || sourceIndex == targetIndex)
        {
            return -1;
        }
        var insert = targetIndex + (dropAfter ? 1 : 0);
        if (insert > sourceIndex) insert--;
        return Math.Clamp(insert, 0, count - 1);
    }
}
