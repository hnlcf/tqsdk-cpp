using System.Text;

namespace TqSdk.Table;

/// <summary>
/// 表格文本导出：CSV（文件）与 TSV（剪贴板）。纯函数，便于单测。
/// 字段包含分隔符、双引号或换行时按 RFC 4180 加引号并双写内部引号。
/// </summary>
public static class TableExport
{
    public static string BuildCsv(
        IReadOnlyList<string> headers,
        IEnumerable<IEnumerable<string>> rows) => Build(headers, rows, ',');

    public static string BuildTsv(
        IReadOnlyList<string> headers,
        IEnumerable<IEnumerable<string>> rows) => Build(headers, rows, '\t');

    public static string Build(
        IReadOnlyList<string> headers,
        IEnumerable<IEnumerable<string>> rows,
        char delimiter)
    {
        var builder = new StringBuilder();
        AppendRow(builder, headers, delimiter);
        foreach (var row in rows) AppendRow(builder, row, delimiter);
        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, IEnumerable<string> values, char delimiter)
    {
        var first = true;
        foreach (var value in values)
        {
            if (!first) builder.Append(delimiter);
            first = false;
            builder.Append(Escape(value, delimiter));
        }
        builder.Append('\n');
    }

    private static string Escape(string? value, char delimiter)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var mustQuote = value.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0;
        return mustQuote ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
