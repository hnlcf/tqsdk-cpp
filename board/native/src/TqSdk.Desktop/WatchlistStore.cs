using System.Text.Json;

namespace TqSdk.Desktop;

internal sealed record WatchlistEntry(string Symbol, string Name);

internal sealed class WatchlistTabState
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<WatchlistEntry> Items { get; set; } = [];
}

internal sealed class WatchlistState
{
    public int SchemaVersion { get; set; } = 2;
    public List<WatchlistTabState> Tabs { get; set; } = [];
}

/// <summary>
/// 自选列表持久化。v2 保存多个标签页；读取时兼容旧版“自选数组”文件。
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
        Path = path
            ?? Environment.GetEnvironmentVariable("TQSDK_WATCHLIST_PATH")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "watchlist.json");
    }

    public string Path { get; }

    public WatchlistState LoadState()
    {
        try
        {
            if (!File.Exists(Path)) return new WatchlistState();
            var json = File.ReadAllText(Path);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                // 旧版文件：[{"Symbol":"...","Name":"..."}]
                var legacy = JsonSerializer.Deserialize<List<WatchlistEntry>>(json, JsonOptions) ?? [];
                return new WatchlistState
                {
                    Tabs =
                    [
                        new WatchlistTabState
                        {
                            Id = "default",
                            Name = "自选 1",
                            Items = NormalizeEntries(legacy),
                        },
                    ],
                };
            }
            var state = JsonSerializer.Deserialize<WatchlistState>(json, JsonOptions) ?? new WatchlistState();
            state.Tabs = state.Tabs
                .Where(tab => tab is not null)
                .Select((tab, index) =>
                {
                    tab.Id = string.IsNullOrWhiteSpace(tab.Id) ? $"tab-{index + 1}" : tab.Id.Trim();
                    tab.Name = string.IsNullOrWhiteSpace(tab.Name) ? $"自选 {index + 1}" : tab.Name.Trim();
                    tab.Items = NormalizeEntries(tab.Items);
                    return tab;
                })
                .DistinctBy(tab => tab.Id)
                .ToList();
            return state;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Watchlist", $"load failed {Path}", exception);
            return new WatchlistState();
        }
    }

    /// <summary>兼容旧调用：返回第一个标签页的合约，供测试/迁移使用。</summary>
    public IReadOnlyList<WatchlistEntry> Load() =>
        LoadState().Tabs.FirstOrDefault()?.Items ?? [];

    /// <summary>兼容旧调用：把一个列表写成默认标签页。</summary>
    public void Save(IEnumerable<WatchItem> items)
    {
        SaveState(new WatchlistState
        {
            Tabs =
            [
                new WatchlistTabState
                {
                    Id = "default",
                    Name = "自选 1",
                    Items = NormalizeEntries(items
                        .Select(item => new WatchlistEntry(item.Symbol, item.Name))
                        .ToList()),
                },
            ],
        });
    }

    public void SaveState(WatchlistState state)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(state, JsonOptions);
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Watchlist", $"save failed {Path}", exception);
        }
    }

    private static List<WatchlistEntry> NormalizeEntries(IEnumerable<WatchlistEntry>? entries) =>
        (entries ?? [])
        .Where(entry => !string.IsNullOrWhiteSpace(entry.Symbol))
        .DistinctBy(entry => entry.Symbol, StringComparer.Ordinal)
        .ToList();
}
