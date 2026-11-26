using System.Text.Json;

namespace TqSdk.Desktop;

/// <summary>主窗口位置/大小/最大化状态。坐标使用 Avalonia 的像素坐标。</summary>
internal sealed class WindowPlacement
{
    public int? X { get; set; }
    public int? Y { get; set; }
    public double Width { get; set; } = 1600;
    public double Height { get; set; } = 980;
    public string State { get; set; } = "Normal";
}

/// <summary>
/// 主窗口几何配置。默认保存在 ~/.local/share/tqsdk/board/window.json，
/// 可用 TQSDK_WINDOW_PLACEMENT 指定其它文件；文件本身可直接编辑。
/// </summary>
internal sealed class WindowPlacementStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public WindowPlacementStore(string? path = null)
    {
        Path = path
            ?? Environment.GetEnvironmentVariable("TQSDK_WINDOW_PLACEMENT")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "window.json");
    }

    public string Path { get; }

    public WindowPlacement? Load()
    {
        try
        {
            if (!File.Exists(Path)) return null;
            return JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(Path), JsonOptions);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Window", $"placement load failed {Path}", exception);
            return null;
        }
    }

    public void Save(WindowPlacement placement)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(placement, JsonOptions));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Window", $"placement save failed {Path}", exception);
        }
    }
}
