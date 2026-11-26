using System.Text.Json;
using System.Text.Json.Serialization;

namespace TqSdk.Table;

public sealed class TableColumnLayout
{
    public double Width { get; set; }
    public bool IsVisible { get; set; } = true;
}

public sealed class TableLayout
{
    public Dictionary<string, TableColumnLayout> Columns { get; set; } = new(StringComparer.Ordinal);
    public string? SortKey { get; set; }
    public string? SortDirection { get; set; }

    /// <summary>用户拖动表头后的列顺序；缺失时使用声明顺序。</summary>
    public List<string>? ColumnOrder { get; set; }
}

[JsonSerializable(typeof(TableLayoutDocument))]
internal partial class TableJsonContext : JsonSerializerContext;

public sealed class TableLayoutDocument
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, TableLayout> Tables { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 交易表格的列宽/显隐/排序持久化。写在 workspace 根目录，跨页面共享。
/// 每次保存都采用临时文件 + 原子替换，避免进程中断留下半个 JSON。
/// </summary>
public sealed class TableLayoutStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = TableJsonContext.Default,
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private TableLayoutDocument _document;

    public TableLayoutStore(string path)
    {
        _path = path;
        _document = Load(path);
    }

    public string Path => _path;

    public TableLayout GetTable(string tableId)
    {
        lock (_gate)
        {
            if (_document.Tables.TryGetValue(tableId, out var layout)) return layout;
            layout = new TableLayout();
            _document.Tables[tableId] = layout;
            return layout;
        }
    }

    public double? GetWidth(string tableId, string columnKey)
    {
        lock (_gate)
        {
            return _document.Tables.TryGetValue(tableId, out var table)
                   && table.Columns.TryGetValue(columnKey, out var column)
                   && column.Width > 0
                ? column.Width
                : null;
        }
    }

    public bool GetVisible(string tableId, string columnKey)
    {
        lock (_gate)
        {
            return !_document.Tables.TryGetValue(tableId, out var table)
                   || !table.Columns.TryGetValue(columnKey, out var column)
                   || column.IsVisible;
        }
    }

    public IReadOnlyList<string>? GetOrder(string tableId)
    {
        lock (_gate)
        {
            return _document.Tables.TryGetValue(tableId, out var table)
                   && table.ColumnOrder is { Count: > 0 }
                ? table.ColumnOrder.ToArray()
                : null;
        }
    }

    public bool SetOrder(string tableId, IReadOnlyList<string> order)
    {
        if (order.Count == 0) return false;
        lock (_gate)
        {
            var table = GetTableLocked(tableId);
            if (table.ColumnOrder is not null && table.ColumnOrder.SequenceEqual(order)) return false;
            table.ColumnOrder = order.ToList();
            return true;
        }
    }

    public (string? Key, TableSortDirection Direction) GetSort(string tableId)
    {
        lock (_gate)
        {
            if (!_document.Tables.TryGetValue(tableId, out var table)) return (null, TableSortDirection.None);
            var direction = table.SortDirection switch
            {
                "ascending" => TableSortDirection.Ascending,
                "descending" => TableSortDirection.Descending,
                _ => TableSortDirection.None,
            };
            return (table.SortKey, direction);
        }
    }

    public bool SetWidth(string tableId, string columnKey, double width)
    {
        if (!double.IsFinite(width) || width <= 1) return false;
        var normalized = Math.Round(Math.Clamp(width, 24, 4096) * 2, MidpointRounding.AwayFromZero) / 2;
        lock (_gate)
        {
            var table = GetTableLocked(tableId);
            if (!table.Columns.TryGetValue(columnKey, out var column))
            {
                column = new TableColumnLayout();
                table.Columns[columnKey] = column;
            }
            if (Math.Abs(column.Width - normalized) < 0.01) return false;
            column.Width = normalized;
            return true;
        }
    }

    public bool SetVisible(string tableId, string columnKey, bool visible)
    {
        lock (_gate)
        {
            var table = GetTableLocked(tableId);
            if (!table.Columns.TryGetValue(columnKey, out var column))
            {
                column = new TableColumnLayout();
                table.Columns[columnKey] = column;
            }
            if (column.IsVisible == visible) return false;
            column.IsVisible = visible;
            return true;
        }
    }

    public bool SetSort(string tableId, string? key, TableSortDirection direction)
    {
        lock (_gate)
        {
            var table = GetTableLocked(tableId);
            var nextKey = direction == TableSortDirection.None ? null : key;
            var nextDirection = direction switch
            {
                TableSortDirection.Ascending => "ascending",
                TableSortDirection.Descending => "descending",
                _ => null,
            };
            if (table.SortKey == nextKey && table.SortDirection == nextDirection) return false;
            table.SortKey = nextKey;
            table.SortDirection = nextDirection;
            return true;
        }
    }

    public void Save()
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(_document, JsonOptions);
        }
        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, _path, overwrite: true);
    }

    private TableLayout GetTableLocked(string tableId)
    {
        if (_document.Tables.TryGetValue(tableId, out var layout)) return layout;
        layout = new TableLayout();
        _document.Tables[tableId] = layout;
        return layout;
    }

    private static TableLayoutDocument Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new TableLayoutDocument();
            var json = File.ReadAllText(path);
            var document = JsonSerializer.Deserialize<TableLayoutDocument>(json, JsonOptions);
            return document ?? new TableLayoutDocument();
        }
        catch
        {
            return new TableLayoutDocument();
        }
    }
}
