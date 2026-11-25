namespace TqSdk.Table;

public enum TableSortDirection
{
    None,
    Ascending,
    Descending,
}

public sealed record TableSortDescriptor(string Key, TableSortDirection Direction);

/// <summary>
/// 单列排序状态机。点击同一表头在 升序 -> 降序 -> 取消 之间循环，
/// 切换到另一列时从升序开始。排序始终稳定（同值保持原始行序）。
/// </summary>
public sealed class TableSortState
{
    private TableSortDescriptor? _current;

    public TableSortDescriptor? Current => _current;

    public void Restore(string? key, TableSortDirection direction)
    {
        _current = string.IsNullOrWhiteSpace(key) || direction == TableSortDirection.None
            ? null
            : new TableSortDescriptor(key, direction);
    }

    public TableSortDescriptor? Toggle(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return _current;
        if (_current is null || !string.Equals(_current.Key, key, StringComparison.Ordinal))
        {
            _current = new TableSortDescriptor(key, TableSortDirection.Ascending);
            return _current;
        }

        _current = _current.Direction switch
        {
            TableSortDirection.Ascending => _current with { Direction = TableSortDirection.Descending },
            TableSortDirection.Descending => null,
            _ => new TableSortDescriptor(key, TableSortDirection.Ascending),
        };
        return _current;
    }

    public IReadOnlyList<T> Apply<T>(IEnumerable<T> rows, Func<T, string, object?> keySelector)
    {
        var source = rows as IReadOnlyList<T> ?? rows.ToList();
        if (_current is null || source.Count < 2) return source;

        var key = _current.Key;
        var descending = _current.Direction == TableSortDirection.Descending;
        return source
            .Select((row, index) => (Row: row, Index: index, Value: keySelector(row, key)))
            .OrderBy(item => item, Comparer<(T Row, int Index, object? Value)>.Create((left, right) =>
            {
                var compared = CompareValues(left.Value, right.Value);
                if (compared == 0) return left.Index.CompareTo(right.Index);
                return descending ? -compared : compared;
            }))
            .Select(item => item.Row)
            .ToList();
    }

    private static int CompareValues(object? left, object? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return 1;
        if (right is null) return -1;

        if (IsNumeric(left) && IsNumeric(right))
        {
            return ToDouble(left).CompareTo(ToDouble(right));
        }
        if (left is string leftText && right is string rightText)
        {
            return string.Compare(leftText, rightText, StringComparison.OrdinalIgnoreCase);
        }
        if (left.GetType() == right.GetType() && left is IComparable comparable)
        {
            return comparable.CompareTo(right);
        }
        return string.Compare(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumeric(object value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static double ToDouble(object value) => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
}
