using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TqSdk.Table;

/// <summary>
/// 声明式表格列。Value 既用于显示，也用于默认排序；
/// CellFactory 非空时完全接管单元格内容（例如行内操作按钮）。
/// </summary>
public sealed class TableColumn<T>
{
    public required string Key { get; init; }
    public required string Header { get; init; }
    public required Func<T, object?> Value { get; init; }
    /// <summary>可选排序键；为空时使用 Value。用于显示文本但按数值排序的列。</summary>
    public Func<T, object?>? SortValue { get; init; }
    public double Width { get; init; } = 100;
    public double MinWidth { get; init; } = 36;
    public HorizontalAlignment Alignment { get; init; } = HorizontalAlignment.Left;
    public string? Format { get; init; }
    public Func<T, IBrush?>? Foreground { get; init; }
    public Func<T, Control?>? CellFactory { get; init; }
    public Func<T, string?>? Tooltip { get; init; }
    public bool CanSort { get; init; } = true;
    /// <summary>操作按钮等纯 UI 列不参与 CSV/剪贴板导出。</summary>
    public bool Exportable { get; init; } = true;
    public bool VisibleByDefault { get; init; } = true;
}

/// <summary>表格主题色。由宿主应用传入，库本身不绑定具体主题。</summary>
public sealed record TableTheme(
    IBrush Text,
    IBrush Muted,
    IBrush Accent,
    IBrush Up,
    IBrush Down,
    IBrush PanelAlt)
{
    public static TableTheme Default { get; } = new(
        Brush.Parse("#d8e1ea"),
        Brush.Parse("#93a4b8"),
        Brush.Parse("#e8b65a"),
        Brush.Parse("#f6465d"),
        Brush.Parse("#0ecb81"),
        Brush.Parse("#151c25"));
}
