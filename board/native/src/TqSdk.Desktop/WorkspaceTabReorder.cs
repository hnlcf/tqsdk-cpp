namespace TqSdk.Desktop;

/// <summary>
/// 顶层自定义标签拖拽重排的纯索引计算。first/last 是自定义标签在
/// MainTabs.Items 中的闭区间；insertIndex 表示“插入到该下标之前”。
/// 返回 null 表示无需移动（越界、落在静态标签区或位置未变）。
/// </summary>
internal static class WorkspaceTabReorder
{
    public static int? Resolve(int current, int insertIndex, int first, int last)
    {
        if (first > last || current < first || current > last) return null;
        insertIndex = Math.Clamp(insertIndex, first, last + 1);
        if (insertIndex > current) insertIndex--;
        insertIndex = Math.Clamp(insertIndex, first, last);
        return insertIndex == current ? null : insertIndex;
    }
}
