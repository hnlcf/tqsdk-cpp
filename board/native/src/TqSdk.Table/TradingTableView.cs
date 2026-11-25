using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;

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

    public TradingTableView(
        string tableId,
        IEnumerable<TableColumn<T>> columns,
        TableLayoutStore? layouts = null,
        Func<T, string>? rowKey = null,
        TableTheme? theme = null)
    {
        _tableId = tableId;
        _layouts = layouts;
        _rowKey = rowKey;
        _theme = theme ?? TableTheme.Default;
        _columns = columns.ToList();
        _columnsByKey = _columns.ToDictionary(column => column.Key, StringComparer.Ordinal);
        var (sortKey, sortDirection) = layouts?.GetSort(tableId) ?? (null, TableSortDirection.None);
        _sort.Restore(sortKey, sortDirection);

        _table = new TableView
        {
            Background = Brushes.Transparent,
            FontSize = 12,
            CanUserResizeColumns = true,
            SelectionMode = Avalonia.Controls.SelectionMode.Single,
        };
        foreach (var column in _columns) AddColumn(column);
        _table.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        _table.AddHandler(
            PointerPressedEvent,
            OnHeaderPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _table.DoubleTapped += (_, _) =>
        {
            if (_table.SelectedItem is T row) RowActivated?.Invoke(this, row);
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
            FontSize = 12,
            Foreground = _theme.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Margin = new Thickness(0, 24, 0, 0),
        };
        _count = new TextBlock
        {
            FontSize = 11,
            Foreground = _theme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        var columnButton = new Button
        {
            Content = "列",
            FontSize = 10,
            Height = 19,
            Padding = new Thickness(7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = _theme.PanelAlt,
        };
        columnButton.Flyout = BuildColumnChooser();
        ToolTip.SetTip(columnButton, "选择显示列；拖动表头分隔线调整列宽；点击表头排序");
        _tools = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _tools.Children.Add(columnButton);
        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Height = 22,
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
    public Func<T, ContextMenu?>? ContextMenuFactory { get; set; }
    public Func<T, bool>? RowFilter { get; set; }
    public T? SelectedItem => _table.SelectedItem as T;

    /// <summary>
    /// 在表格工具条上添加一个筛选开关。表格只维护一个过滤器，
    /// 因此同一张表通常只应添加一个开关。
    /// </summary>
    public CheckBox AddFilterToggle(string label, Func<T, bool> predicate)
    {
        var check = new CheckBox
        {
            Content = label,
            FontSize = 10,
            Height = 19,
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

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(_table).Properties.IsLeftButtonPressed) return;
        if (args.Source is Visual source && source.GetVisualAncestors().OfType<Thumb>().Any()) return;
        var header = args.Source is Visual visual
            ? visual.GetVisualAncestors().OfType<TableViewColumnHeader>().FirstOrDefault()
            : null;
        if (header?.Column is null || !_specByViewColumn.TryGetValue(header.Column, out var column)) return;
        if (!column.CanSort) return;
        _sort.Toggle(column.Key);
        var current = _sort.Current;
        _layouts?.SetSort(_tableId, current?.Key, current?.Direction ?? TableSortDirection.None);
        SaveSoon();
        UpdateHeaders();
        ApplyView();
        args.Handled = true;
    }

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
            FontSize = 11.5,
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
            _columnsByKey.TryGetValue(key, out var column) ? column.Value(row) : null);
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
            FontSize = 11,
            Foreground = _theme.Muted,
            Margin = new Thickness(2, 0, 0, 4),
        });
        foreach (var column in _columns)
        {
            var viewColumn = _viewColumns[column.Key];
            var check = new CheckBox
            {
                Content = column.Header,
                FontSize = 11,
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
        FlushSave();
        base.OnDetachedFromVisualTree(e);
    }
}
