using System.Text.Json;

namespace TqSdk.Desktop;

/// <summary>
/// 盘口/分笔成交的列宽偏好。宽度按组件类型共享，写入同目录原子 JSON；
/// 可通过 TQSDK_MARKET_COLUMNS_PATH 指定隔离文件。
/// </summary>
internal sealed class MarketColumnStore
{
    private static readonly Lazy<MarketColumnStore> LazyShared = new(
        () => new MarketColumnStore(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, double[]> _widths = new(StringComparer.Ordinal);

    internal MarketColumnStore(string? path = null)
    {
        _path = path
                ?? Environment.GetEnvironmentVariable("TQSDK_MARKET_COLUMNS_PATH")
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "tqsdk", "board", "market-columns.json");
        try
        {
            if (!File.Exists(_path)) return;
            var loaded = JsonSerializer.Deserialize(
                File.ReadAllText(_path), DesktopJsonContext.Default.DictionaryStringDoubleArray);
            if (loaded is null) return;
            foreach (var (key, widths) in loaded)
            {
                if (widths.Length == 3 && widths.All(value => double.IsFinite(value) && value >= 12))
                {
                    _widths[key] = widths;
                }
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("MarketColumns", $"load failed {_path}", exception);
        }
    }

    public static MarketColumnStore Shared => LazyShared.Value;

    public double[] Load(string key, IReadOnlyList<double> defaults)
    {
        lock (_gate)
        {
            return _widths.TryGetValue(key, out var widths)
                ? (double[])widths.Clone()
                : defaults.ToArray();
        }
    }

    public void Save(string key, IReadOnlyList<double> widths)
    {
        if (widths.Count != 3 || widths.Any(value => !double.IsFinite(value) || value < 12)) return;
        lock (_gate)
        {
            _widths[key] = widths.ToArray();
            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var temporary = _path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(_widths, DesktopJsonContext.Default.DictionaryStringDoubleArray));
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception exception)
            {
                AppLog.Warn("MarketColumns", $"save failed {_path}", exception);
            }
        }
    }
}
