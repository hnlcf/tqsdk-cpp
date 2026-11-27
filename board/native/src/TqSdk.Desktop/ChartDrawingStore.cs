using System.Text.Json;
using TqSdk.Chart.Core;

namespace TqSdk.Desktop;

/// <summary>按 symbol + period 保存用户图表绘图；重启后恢复。</summary>
internal sealed class ChartDrawingStore
{
    public ChartDrawingStore(string? path = null)
    {
        Path = path
            ?? Environment.GetEnvironmentVariable("TQSDK_CHART_DRAWINGS")
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "chart-drawings.json");
    }

    public string Path { get; }

    public ChartDrawingState Load()
    {
        try
        {
            if (!File.Exists(Path)) return new ChartDrawingState();
            var loaded = JsonSerializer.Deserialize(
                File.ReadAllText(Path),
                DesktopJsonContext.Default.ChartDrawingState);
            return loaded ?? new ChartDrawingState();
        }
        catch
        {
            return new ChartDrawingState();
        }
    }

    public void Save(ChartDrawingState state)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = Path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    state with { SchemaVersion = 1 },
                    DesktopJsonContext.Default.ChartDrawingState));
            File.Move(temporary, Path, overwrite: true);
        }
        catch
        {
            // Drawing persistence must never break chart interaction.
        }
    }
}

internal sealed record ChartDrawingState
{
    public int SchemaVersion { get; init; } = 1;
    public Dictionary<string, List<ChartDrawing>> Drawings { get; init; } =
        new(StringComparer.Ordinal);
}
