using System.Diagnostics;
using TqSdk.Ui;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Platform.Storage;

namespace TqSdk.Table;

/// <summary>
/// 面向交易场景的只读表格：列宽/显隐/排序持久化、点击表头排序、
/// 行双击与右键菜单、空态占位。基于 Avalonia 12 的虚拟化 TableView。
/// </summary>
public sealed class TradingTableView<T> : UserControl
    where T : class
{
    private readonly TableTheme _theme;

    private readonly TableView _table;
    private readonly TextBlock _empty;
    private readonly TextBlock _count;
    private readonly List<TableColumn<T>> _columns;
    private readonly Dictionary<string, TableColumn<T>> _columnsByKey;
    private readonly Dictionary<string, TableViewColumn> _viewColumns = new(StringComparer.Ordinal);
    private readonly Dictionary<TableViewColumn, TableColumn<T>> _specByViewColumn = new();
    private readonly TableSortState _sort = new();
    private readonly TableLayoutStore? _layouts;
    private readonly string _tableId;
    private readonly Func<T, string>? _rowKey;
    private readonly DispatcherTimer _saveTimer;
    private readonly StackPanel _tools;
    private IReadOnlyList<T> _rows = Array.Empty<T>();
    private bool _savePending;
    private string? _pendingHeaderKey;
    private Point _pendingHeaderStart;
    private bool _headerDragging;
    private T? _pendingRow;
    private Point _pendingRowStart;
    private bool _rowDragCandidate;
    private bool _rowDragging;
    private static readonly Cursor RowDragCursor = new(StandardCursorType.SizeNorthSouth);

    public TradingTableView(
        string tableId,
        IEnumerable<TableColumn<T>> columns,
        TableLayoutStore? layouts = null,
        Func<T, string>? rowKey = null,
        TableTheme? theme = null,
        bool virtualizeRows = true)
    {
        _tableId = tableId;
        _layouts = layouts;
        _rowKey = rowKey;
        _theme = theme ?? TableTheme.Default;
        _columns = columns.ToList();
        var savedOrder = layouts?.GetOrder(tableId);
        if (savedOrder is { Count: > 0 })
        {
            var rank = savedOrder
                .Select((key, index) => (key, index))
                .ToDictionary(pair => pair.key, pair => pair.index, StringComparer.Ordinal);
            _columns = _columns
                .OrderBy(column => rank.TryGetValue(column.Key, out var index) ? index : int.MaxValue)
                .ToList();
        }
        _columnsByKey = _columns.ToDictionary(column => column.Key, StringComparer.Ordinal);
        var (sortKey, sortDirection) = layouts?.GetSort(tableId) ?? (null, TableSortDirection.None);
        _sort.Restore(sortKey, sortDirection);

        _table = new TableView
        {
            Background = Brushes.Transparent,
            FontSize = UiTokens.Fonts.Body,
            CanUserResizeColumns = true,
            SelectionMode = Avalonia.Controls.SelectionMode.Single,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (!virtualizeRows)
        {
            // 页签内的策略表格需要在隐藏→可见切换后一次性完成行实现。
            // NativeAOT 下虚拟化 TableView 偶尔停留在旧视口，只渲染首行。
            _table.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel
            {
                Orientation = Orientation.Vertical,
            });
        }
        foreach (var column in _columns) AddColumn(column);
        _table.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        _table.AddHandler(
            PointerPressedEvent,
            OnHeaderPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.AddHandler(
            PointerMovedEvent,
            OnHeaderPointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.AddHandler(
            PointerReleasedEvent,
            OnHeaderPointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.AddHandler(
            PointerPressedEvent,
            OnRowPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.AddHandler(
            PointerMovedEvent,
            OnRowPointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.AddHandler(
            PointerReleasedEvent,
            OnRowPointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.DoubleTapped += (_, _) =>
        {
            if (_table.SelectedItem is T row) RowActivated?.Invoke(this, row);
        };
        _table.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.C || !args.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            if (await CopyToClipboardAsync(selectedOnly: true)) args.Handled = true;
        };
        _table.ContextRequested += (_, args) =>
        {
            if (_table.SelectedItem is not T row || ContextMenuFactory is null) return;
            var menu = ContextMenuFactory(row);
            if (menu is null) return;
            menu.Open(_table);
            args.Handled = true;
        };

        _empty = new TextBlock
        {
            Text = "暂无数据",
            FontSize = UiTokens.Fonts.Body,
            Foreground = _theme.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Margin = new Thickness(0, 24, 0, 0),
        };
        _count = new TextBlock
        {
            FontSize = UiTokens.Fonts.Label,
            Foreground = _theme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        var columnButton = new Button
        {
            Content = "列",
            FontSize = UiTokens.Fonts.Caption,
            Height = 22,
            Padding = new Thickness(7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = _theme.PanelAlt,
        };
        columnButton.Flyout = BuildColumnChooser();
        ToolTip.SetTip(columnButton, "选择显示列；拖动表头分隔线调整列宽；点击表头排序");
        var copyButton = ToolbarButton("复制", "复制全部可见行；Ctrl+C 复制选中行（Tab 分隔，可直接粘贴到 Excel）");
        copyButton.Click += async (_, _) => await CopyToClipboardAsync();
        var exportButton = ToolbarButton("导出", "导出全部可见行到 CSV 文件");
        exportButton.Click += OnExportClick;
        _tools = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _tools.Children.Add(copyButton);
        _tools.Children.Add(exportButton);
        _tools.Children.Add(columnButton);
        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Height = 26,
        };
        toolbar.Children.Add(_count);
        toolbar.Children.Add(_tools);
        Grid.SetColumn(_tools, 1);

        var content = new Grid();
        content.Children.Add(_table);
        content.Children.Add(_empty);
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
        };
        root.Children.Add(toolbar);
        root.Children.Add(content);
        Grid.SetRow(content, 1);
        Content = root;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _saveTimer.Tick += (_, _) => FlushSave();
        UpdateHeaders();
        UpdateCount();
    }

    public event EventHandler<T>? RowActivated;
    public event EventHandler? SelectionChanged;
    /// <summary>启用行拖动排序；宿主在事件里移动自己的集合。</summary>
    public bool CanReorderRows { get; set; }
    public event EventHandler<TableRowReorderEventArgs<T>>? RowReorderRequested;
    public Func<T, ContextMenu?>? ContextMenuFactory { get; set; }
    public Func<T, bool>? RowFilter { get; set; }
    public T? SelectedItem => _table.SelectedItem as T;

    /// <summary>当前经过筛选/排序后的可见行（与表格显示顺序一致）。</summary>
    public IReadOnlyList<T> VisibleRows =>
        (_table.ItemsSource as IEnumerable<T>)?.ToList() ?? [];

    /// <summary>导出全部可见行为 CSV 文本（含可见列表头）。</summary>
    public string BuildCsv() => TableExport.BuildCsv(ExportHeaders(), ExportValues(VisibleRows));

    /// <summary>复制到剪贴板时使用 TSV，保留表头，便于直接粘贴到 Excel。</summary>
    public string BuildClipboardText() => TableExport.BuildTsv(ExportHeaders(), ExportValues(VisibleRows));

    public async Task<bool> CopyToClipboardAsync(bool selectedOnly = false, IClipboard? clipboard = null)
    {
        try
        {
            clipboard ??= TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return false;
            var rows = selectedOnly && SelectedItem is T selected ? new[] { selected } : VisibleRows;
            if (rows.Count == 0) return false;
            await clipboard.SetTextAsync(TableExport.BuildTsv(ExportHeaders(), ExportValues(rows)));
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[TqSdk.Table] clipboard copy failed: {exception}");
            return false;
        }
    }

    public async Task<bool> ExportCsvAsync(Stream stream)
    {
        try
        {
            await using var writer = new StreamWriter(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
                4096,
                leaveOpen: true);
            await writer.WriteAsync(BuildCsv());
            await writer.FlushAsync();
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[TqSdk.Table] CSV export failed: {exception}");
            return false;
        }
    }

    public async Task<bool> ExportCsvAsync(string path)
    {
        try
        {
            await using var stream = File.Create(path);
            return await ExportCsvAsync(stream);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[TqSdk.Table] CSV export failed: {exception}");
            return false;
        }
    }

    private List<TableColumn<T>> ExportColumns() =>
        _columns
            .Where(column => column.Exportable
                             && _viewColumns.TryGetValue(column.Key, out var view)
                             && view.IsVisible)
            .ToList();

    private List<string> ExportHeaders() =>
        ExportColumns().Select(column => column.Header).ToList();

    private IEnumerable<IEnumerable<string>> ExportValues(IEnumerable<T> rows)
    {
        var columns = ExportColumns();
        foreach (var row in rows)
        {
            yield return columns
                .Select(column => FormatValue(column, column.Value(row)))
                .ToList();
        }
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出表格 CSV",
                SuggestedFileName = $"tq-{_tableId}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
                DefaultExtension = "csv",
                FileTypeChoices =
                [
                    new FilePickerFileType("CSV 文件")
                    {
                        Patterns = ["*.csv"],
                        MimeTypes = ["text/csv"],
                    },
                ],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await ExportCsvAsync(stream);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[TqSdk.Table] CSV picker failed: {exception}");
        }
    }

    private Button ToolbarButton(string content, string tip)
    {
        var button = new Button
        {
            Content = content,
            FontSize = UiTokens.Fonts.Caption,
            Height = 22,
            Padding = new Thickness(7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = _theme.PanelAlt,
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>
    /// 在表格工具条上添加一个筛选开关。表格只维护一个过滤器，
    /// 因此同一张表通常只应添加一个开关。
    /// </summary>
    public CheckBox AddFilterToggle(string label, Func<T, bool> predicate)
    {
        var check = new CheckBox
        {
            Content = label,
            FontSize = UiTokens.Fonts.Caption,
            Height = 22,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        check.Click += (_, _) =>
        {
            RowFilter = check.IsChecked == true ? predicate : null;
            ApplyView();
        };
        _tools.Children.Insert(Math.Max(0, _tools.Children.Count - 1), check);
        return check;
    }

    public void SetRows(IEnumerable<T> rows)
    {
        _rows = rows as IReadOnlyList<T> ?? rows.ToList();
        ApplyView();
    }

    public void SetEmptyText(string text) => _empty.Text = text;

    public void RefreshView() => ApplyView();

    /// <summary>
    /// 页签从隐藏变为可见时强制重建行容器。Avalonia 的虚拟化 ListBox 在
    /// NativeAOT 下如果先在隐藏状态测量为一行，再显示时可能继续沿用旧的
    /// 视口，只实现第一行；重挂 ItemsSource 并重新布局可修复该状态。
    /// </summary>
    public void RefreshLayout()
    {
        if (TopLevel.GetTopLevel(_table) is null) return;
        var selectedKey = _table.SelectedItem is T selected && _rowKey is not null
            ? _rowKey(selected)
            : null;
        var source = _table.ItemsSource;
        if (source is null)
        {
            ApplyView();
            return;
        }
        _table.ItemsSource = null;
        _table.InvalidateMeasure();
        _table.UpdateLayout();
        _table.ItemsSource = source;
        _table.InvalidateMeasure();
        _table.InvalidateArrange();
        _table.UpdateLayout();
        var presenter = _table.GetVisualDescendants().OfType<ItemsPresenter>().FirstOrDefault();
        var scroll = presenter?
            .GetVisualAncestors()
            .OfType<ScrollViewer>()
            .FirstOrDefault();
        presenter?.InvalidateMeasure();
        presenter?.UpdateLayout();
        scroll?.InvalidateMeasure();
        scroll?.InvalidateArrange();
        scroll?.UpdateLayout();
        if (source.Cast<T>().FirstOrDefault() is { } first)
        {
            _table.ScrollIntoView(first);
            _table.UpdateLayout();
        }
        if (selectedKey is not null && _rowKey is not null)
        {
            var match = source.Cast<T>().FirstOrDefault(
                row => string.Equals(_rowKey(row), selectedKey, StringComparison.Ordinal));
            if (match is not null) _table.SelectedItem = match;
        }
        if (scroll is not null) scroll.Offset = default;
        presenter?.InvalidateMeasure();
        presenter?.UpdateLayout();
        scroll?.UpdateLayout();
        _table.InvalidateVisual();
    }

    private void AddColumn(TableColumn<T> column)
    {
        var width = _layouts?.GetWidth(_tableId, column.Key) ?? column.Width;
        var visible = _layouts?.GetVisible(_tableId, column.Key) ?? column.VisibleByDefault;
        var viewColumn = new TableViewColumn
        {
            Header = column.Header,
            Width = new GridLength(width),
            MinWidth = column.MinWidth,
            CanUserResize = true,
            HorizontalContentAlignment = column.Alignment,
            IsVisible = visible,
            CellTemplate = new FuncDataTemplate<T>(
                (row, _) => BuildCell(row, column),
                supportsRecycling: false),
        };
        viewColumn.PropertyChanged += (_, args) =>
        {
            if (args.Property != TableViewColumn.ActualWidthProperty || viewColumn.ActualWidth <= 1) return;
            if (_layouts?.SetWidth(_tableId, column.Key, viewColumn.ActualWidth) == true) SaveSoon();
        };
        _viewColumns[column.Key] = viewColumn;
        _specByViewColumn[viewColumn] = column;
        _table.Columns.Add(viewColumn);
    }

    /// <summary>当前列顺序（包含隐藏列），供保存/测试使用。</summary>
    public IReadOnlyList<string> ColumnOrder => _columns.Select(column => column.Key).ToArray();

    /// <summary>按行键选中行；找不到返回 false。</summary>
    public bool SelectRowByKey(string key)
    {
        if (_rowKey is null) return false;
        var match = (_table.ItemsSource as IEnumerable<T>)?.FirstOrDefault(
            row => string.Equals(_rowKey(row), key, StringComparison.Ordinal));
        if (match is null) return false;
        _table.SelectedItem = match;
        return true;
    }

    /// <summary>相对当前选中行滚动选择，用于自选列表滚轮切合约。</summary>
    public bool SelectOffset(int offset)
    {
        var rows = (_table.ItemsSource as IEnumerable<T>)?.ToList() ?? [];
        if (rows.Count == 0) return false;
        var current = _table.SelectedItem is T selected ? rows.IndexOf(selected) : -1;
        if (current < 0) current = offset >= 0 ? -1 : 0;
        var next = (current + offset + rows.Count) % rows.Count;
        _table.SelectedItem = rows[next];
        return true;
    }

    private void OnRowPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!CanReorderRows || _sort.Current is not null || RowFilter is not null) return;
        if (!args.GetCurrentPoint(_table).Properties.IsLeftButtonPressed) return;
        var point = args.GetPosition(_table);
        if (RowAt(point)?.DataContext is not T row) return;
        _pendingRow = row;
        _pendingRowStart = point;
        _rowDragCandidate = true;
        _rowDragging = false;
    }

    private void OnRowPointerMoved(object? sender, PointerEventArgs args)
    {
        if (!_rowDragCandidate || _pendingRow is null) return;
        if (!args.GetCurrentPoint(_table).Properties.IsLeftButtonPressed)
        {
            ResetRowDrag();
            return;
        }
        var point = args.GetPosition(_table);
        if (!_rowDragging)
        {
            var dx = point.X - _pendingRowStart.X;
            var dy = point.Y - _pendingRowStart.Y;
            if (dx * dx + dy * dy < 36) return;
            _rowDragging = true;
            _table.Cursor = RowDragCursor;
            args.Pointer.Capture(_table);
        }
        args.Handled = true;
    }

    private void OnRowPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (!_rowDragCandidate) return;
        var source = _pendingRow;
        var dragging = _rowDragging;
        var point = args.GetPosition(_table);
        ResetRowDrag();
        if (!dragging || source is null) return;
        args.Pointer.Capture(null);
        args.Handled = true;
        var targetVisual = RowAt(point);
        if (targetVisual?.DataContext is not T target || ReferenceEquals(source, target)) return;
        var top = targetVisual.TranslatePoint(new Point(0, 0), _table)?.Y ?? point.Y;
        var dropAfter = point.Y > top + Math.Max(1, targetVisual.Bounds.Height) / 2;
        RequestRowReorder(source, target, dropAfter);
    }

    /// <summary>请求把 source 移到 target 前/后；拖拽与自动化测试共用。</summary>
    public bool RequestRowReorder(T source, T target, bool dropAfter)
    {
        if (!CanReorderRows || _sort.Current is not null || RowFilter is not null) return false;
        var sourceIndex = IndexOfRow(source);
        var targetIndex = IndexOfRow(target);
        if (sourceIndex < 0 || targetIndex < 0) return false;
        var insertIndex = TableRowReorderMath.InsertIndex(
            sourceIndex,
            targetIndex,
            dropAfter,
            _rows.Count);
        if (insertIndex < 0) return false;
        RowReorderRequested?.Invoke(this, new TableRowReorderEventArgs<T>(source, insertIndex));
        return true;
    }

    private void ResetRowDrag()
    {
        var wasDragging = _rowDragging;
        _pendingRow = null;
        _rowDragCandidate = false;
        _rowDragging = false;
        if (wasDragging) _table.Cursor = Cursor.Default;
    }

    private TableViewRow? RowAt(Point point) =>
        _table.InputHitTest(point) is Visual visual
            ? visual.GetVisualAncestors().Prepend(visual).OfType<TableViewRow>().FirstOrDefault()
            : null;

    private int IndexOfRow(T row)
    {
        for (var index = 0; index < _rows.Count; index++)
        {
            if (ReferenceEquals(_rows[index], row)) return index;
        }
        return -1;
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(_table).Properties.IsLeftButtonPressed) return;
        if (args.Source is Visual source && source.GetVisualAncestors().OfType<Thumb>().Any()) return;
        var key = HeaderKeyAt(args.GetPosition(_table));
        if (key is null) return;
        _pendingHeaderKey = key;
        _pendingHeaderStart = args.GetPosition(_table);
        _headerDragging = false;
        // 先不排序：释放时若没有拖动才按点击处理，避免拖列头误触排序。
        args.Handled = true;
    }

    private void OnHeaderPointerMoved(object? sender, PointerEventArgs args)
    {
        if (_pendingHeaderKey is null) return;
        if (!args.GetCurrentPoint(_table).Properties.IsLeftButtonPressed) return;
        var point = args.GetPosition(_table);
        if (!_headerDragging)
        {
            var dx = point.X - _pendingHeaderStart.X;
            var dy = point.Y - _pendingHeaderStart.Y;
            if (Math.Abs(dx) + Math.Abs(dy) < 8) return;
            _headerDragging = true;
        }
        args.Handled = true;
    }

    private void OnHeaderPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        var fromKey = _pendingHeaderKey;
        if (fromKey is null) return;
        var dragging = _headerDragging;
        _pendingHeaderKey = null;
        _headerDragging = false;
        if (dragging)
        {
            var targetKey = HeaderKeyAt(args.GetPosition(_table));
            if (targetKey is not null && targetKey != fromKey) ReorderColumn(fromKey, targetKey);
            args.Handled = true;
            return;
        }
        if (!_columnsByKey.TryGetValue(fromKey, out var column) || !column.CanSort) return;
        _sort.Toggle(column.Key);
        var current = _sort.Current;
        _layouts?.SetSort(_tableId, current?.Key, current?.Direction ?? TableSortDirection.None);
        SaveSoon();
        UpdateHeaders();
        ApplyView();
        args.Handled = true;
    }

    private string? HeaderKeyAt(Point point)
    {
        if (_table.InputHitTest(point) is not Visual visual) return null;
        var header = visual.GetVisualAncestors().Prepend(visual)
            .OfType<TableViewColumnHeader>()
            .FirstOrDefault();
        return header?.Column is { } viewColumn
               && _specByViewColumn.TryGetValue(viewColumn, out var column)
            ? column.Key
            : null;
    }

    /// <summary>把 fromKey 列移动到 toKey 列之前，供表头拖拽和自动化验证共用。</summary>
    public bool MoveColumnBefore(string fromKey, string toKey)
    {
        var from = _columns.FindIndex(column => column.Key == fromKey);
        var to = _columns.FindIndex(column => column.Key == toKey);
        if (from < 0 || to < 0 || from == to) return false;
        var moved = _columns[from];
        _columns.RemoveAt(from);
        if (to > from) to--;
        _columns.Insert(to, moved);
        _table.Columns.Clear();
        foreach (var column in _columns)
        {
            if (_viewColumns.TryGetValue(column.Key, out var viewColumn))
            {
                _table.Columns.Add(viewColumn);
            }
        }
        _layouts?.SetOrder(_tableId, ColumnOrder);
        SaveSoon();
        return true;
    }

    private void ReorderColumn(string fromKey, string toKey) => MoveColumnBefore(fromKey, toKey);

    private Control BuildCell(T row, TableColumn<T> column)
    {
        if (column.CellFactory is not null)
        {
            var custom = column.CellFactory(row);
            if (custom is not null) return custom;
        }

        var text = FormatValue(column, column.Value(row));
        var block = new TextBlock
        {
            Text = text,
            FontSize = UiTokens.Fonts.Body,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = column.Alignment,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(5, 0),
            Foreground = column.Foreground?.Invoke(row) ?? _theme.Text,
        };
        var tooltip = column.Tooltip?.Invoke(row);
        if (!string.IsNullOrWhiteSpace(tooltip)) ToolTip.SetTip(block, tooltip);
        return block;
    }

    private static string FormatValue(TableColumn<T> column, object? value)
    {
        if (value is null) return "";
        if (value is double doubleValue && (!double.IsFinite(doubleValue))) return "--";
        if (value is float floatValue && (!float.IsFinite(floatValue))) return "--";
        if (column.Format is not null && value is IFormattable formattable)
        {
            return formattable.ToString(column.Format, CultureInfo.InvariantCulture);
        }
        return value.ToString() ?? "";
    }

    private void ApplyView()
    {
        var selectedKey = _table.SelectedItem is T selected && _rowKey is not null
            ? _rowKey(selected)
            : null;
        var scroll = _table.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = scroll?.Offset ?? default;

        var filtered = RowFilter is null ? _rows : _rows.Where(RowFilter).ToList();
        var sorted = _sort.Apply(filtered, (row, key) =>
            _columnsByKey.TryGetValue(key, out var column)
                ? column.SortValue?.Invoke(row) ?? column.Value(row)
                : null);
        var current = _table.ItemsSource as IEnumerable<T>;
        if (current is null || !current.SequenceEqual(sorted))
        {
            _table.ItemsSource = null;
            _table.ItemsSource = sorted;
            if (selectedKey is not null && _rowKey is not null)
            {
                var match = sorted.FirstOrDefault(row => string.Equals(_rowKey(row), selectedKey, StringComparison.Ordinal));
                if (match is not null) _table.SelectedItem = match;
            }
            if (scroll is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (scroll.Offset != offset) scroll.Offset = offset;
                });
            }
        }
        _empty.IsVisible = sorted.Count == 0;
        UpdateCount(sorted.Count);
    }

    private void UpdateHeaders()
    {
        var current = _sort.Current;
        foreach (var (key, viewColumn) in _viewColumns)
        {
            if (!_columnsByKey.TryGetValue(key, out var column)) continue;
            viewColumn.Header = current is not null && current.Key == key
                ? column.Header + (current.Direction == TableSortDirection.Descending ? " ▼" : " ▲")
                : column.Header;
        }
    }

    private void UpdateCount(int? visible = null)
    {
        var count = visible ?? _rows.Count;
        _count.Text = RowFilter is null || count == _rows.Count
            ? $"{count} 行"
            : $"{count} / {_rows.Count} 行";
    }

    private Flyout BuildColumnChooser()
    {
        var panel = new StackPanel { Spacing = 2, MinWidth = 150 };
        panel.Children.Add(new TextBlock
        {
            Text = "显示列",
            FontSize = UiTokens.Fonts.Label,
            Foreground = _theme.Muted,
            Margin = new Thickness(2, 0, 0, 4),
        });
        foreach (var column in _columns)
        {
            var viewColumn = _viewColumns[column.Key];
            var check = new CheckBox
            {
                Content = column.Header,
                FontSize = UiTokens.Fonts.Label,
                IsChecked = viewColumn.IsVisible,
                Margin = new Thickness(0),
            };
            check.Click += (_, _) =>
            {
                var visible = check.IsChecked == true;
                viewColumn.IsVisible = visible;
                _layouts?.SetVisible(_tableId, column.Key, visible);
                SaveSoon();
            };
            panel.Children.Add(check);
        }
        return new Flyout { Content = panel };
    }

    private void SaveSoon()
    {
        _savePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushSave()
    {
        _saveTimer.Stop();
        if (!_savePending || _layouts is null) return;
        _savePending = false;
        try
        {
            _layouts.Save();
        }
        catch (Exception exception)
        {
            // 布局文件写失败不应打断行情/交易刷新，但保留诊断线索。
            System.Diagnostics.Debug.WriteLine($"[TqSdk.Table] save layout failed: {exception}");
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _saveTimer.Stop();
        FlushSave();
        base.OnDetachedFromVisualTree(e);
    }
}
