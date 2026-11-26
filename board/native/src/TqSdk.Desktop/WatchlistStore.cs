using System.Text.Json;

namespace TqSdk.Desktop;

internal sealed record WatchlistEntry(string Symbol, string Name);

/// <summary>
/// 自选列表持久化。只保存 symbol/name 和顺序，行情状态不落盘。
/// 写入采用同目录临时文件后原子替换，避免崩溃时留下半个 JSON。
/// </summary>
internal sealed class WatchlistStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public WatchlistStore(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "board",
            "watchlist.json");
    }

    public string Path { get; }

    public IReadOnlyList<WatchlistEntry> Load()
    {
        try
        {
            if (!File.Exists(Path)) return [];
            var entries = JsonSerializer.Deserialize<List<WatchlistEntry>>(
                File.ReadAllText(Path),
                JsonOptions);
            return entries?
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Symbol))
                .DistinctBy(entry => entry.Symbol)
                .ToArray() ?? [];
        }
        catch (Exception exception)
        {
            AppLog.Warn("Watchlist", $"load failed {Path}", exception);
            return [];
        }
    }

    public void Save(IEnumerable<WatchItem> items)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var entries = items
                .Select(item => new WatchlistEntry(item.Symbol, item.Name))
                .ToArray();
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(entries, JsonOptions));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Watchlist", $"save failed {Path}", exception);
        }
    }
}
