using SkiaSharp;
using TqSdk.Contracts;

namespace TqSdk.Desktop;

/// <summary>CTP 结算单本地归档：按账户/交易日保存文本，支持索引、读取和 PDF 导出。</summary>
internal static class SettlementArchive
{
    public static string RootDirectory =>
        Environment.GetEnvironmentVariable("TQSDK_SETTLEMENT_ARCHIVE_DIR")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "board",
            "settlements");

    public static string? Write(
        string accountId,
        SettlementDto settlement,
        string fallbackDay)
    {
        try
        {
            var accountDir = AccountDirectory(accountId);
            Directory.CreateDirectory(accountDir);
            var day = string.IsNullOrWhiteSpace(settlement.TradingDay)
                ? fallbackDay
                : settlement.TradingDay;
            var path = Path.Combine(accountDir, SafeName(day) + ".txt");
            var text =
                $"# CTP settlement {day}\n"
                + $"# account={accountId}\n"
                + $"# broker={settlement.BrokerId}\n"
                + $"# settlement_id={settlement.SettlementId}\n\n"
                + settlement.Content;
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Settlement", "archive failed", exception);
            return null;
        }
    }

    public static IReadOnlyList<string> ListDays(string accountId)
    {
        try
        {
            var directory = AccountDirectory(accountId);
            if (!Directory.Exists(directory)) return [];
            return Directory.EnumerateFiles(directory, "*.txt")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(day => !string.IsNullOrWhiteSpace(day))
                .OrderByDescending(day => day, StringComparer.Ordinal)
                .ToArray()!;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Settlement", "archive index failed", exception);
            return [];
        }
    }

    public static string? Read(string accountId, string day)
    {
        try
        {
            var path = Path.Combine(AccountDirectory(accountId), SafeName(day) + ".txt");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Settlement", "archive read failed", exception);
            return null;
        }
    }

    /// <summary>
    /// 用 Skia PDF 导出纯文本结算单。PDF 内嵌 CJK 字体子集；不引入外部 PDF 依赖。
    /// </summary>
    public static void ExportPdf(string path, string title, string text)
    {
        using var stream = File.Create(path);
        using var document = SKDocument.CreatePdf(stream);
        if (document is null) throw new InvalidOperationException("PDF backend unavailable");
        var typeface = SKFontManager.Default.MatchCharacter('中') ?? SKTypeface.Default;
        using var titleFont = new SKFont(typeface, 12, 1, 0);
        using var bodyFont = new SKFont(typeface, 8.5f, 1, 0);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        const float pageWidth = 595;
        const float pageHeight = 842;
        const float margin = 36;
        const float lineHeight = 12;
        const float bodyTop = 58;
        var maxLines = (int)((pageHeight - bodyTop - margin) / lineHeight);
        var lines = Wrap(text.Replace("\r", "").Split('\n'), bodyFont, paint, pageWidth - margin * 2);
        var pages = Math.Max(1, (int)Math.Ceiling(lines.Count / (double)maxLines));
        var cursor = 0;
        for (var pageIndex = 0; pageIndex < pages; pageIndex++)
        {
            var canvas = document.BeginPage(pageWidth, pageHeight);
            canvas.DrawText(title, margin, 36, SKTextAlign.Left, titleFont, paint);
            canvas.DrawText(
                $"page {pageIndex + 1}/{pages}",
                pageWidth - margin,
                36,
                SKTextAlign.Right,
                bodyFont,
                paint);
            for (var row = 0; row < maxLines && cursor < lines.Count; row++, cursor++)
            {
                canvas.DrawText(
                    lines[cursor],
                    margin,
                    bodyTop + row * lineHeight,
                    SKTextAlign.Left,
                    bodyFont,
                    paint);
            }
            document.EndPage();
        }
        document.Close();
    }

    private static List<string> Wrap(
        IReadOnlyList<string> source,
        SKFont font,
        SKPaint paint,
        float width)
    {
        var result = new List<string>();
        foreach (var line in source)
        {
            if (line.Length == 0)
            {
                result.Add("");
                continue;
            }
            var start = 0;
            while (start < line.Length)
            {
                var end = start + 1;
                while (end <= line.Length
                       && font.MeasureText(line[start..end], paint) <= width)
                {
                    end++;
                }
                if (end == start + 1)
                {
                    end = Math.Min(line.Length, start + 40);
                }
                result.Add(line[start..Math.Min(line.Length, end - 1)]);
                start = Math.Max(start + 1, end - 1);
            }
        }
        return result;
    }

    private static string AccountDirectory(string accountId) =>
        Path.Combine(RootDirectory, SafeName(accountId));

    private static string SafeName(string value) =>
        string.Concat(value.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'
            ? ch
            : '_'));
}
