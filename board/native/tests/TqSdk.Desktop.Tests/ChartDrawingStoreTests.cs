using TqSdk.Chart.Core;

namespace TqSdk.Desktop.Tests;

public sealed class ChartDrawingStoreTests
{
    [Fact]
    public void RoundTripsDrawingsAndCorruptFileFallsBack()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"tqsdk-drawings-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "chart-drawings.json");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ChartDrawingStore(path);
            var state = new ChartDrawingState
            {
                Drawings = new Dictionary<string, List<ChartDrawing>>
                {
                    ["SHFE.rb2701\n1d"] =
                    [
                        new ChartDrawing(
                            "line", "main", ChartDrawingKind.TrendLine,
                            1, 3800, 10, 3850, ""),
                    ],
                },
            };
            store.Save(state);
            var loaded = store.Load();
            var drawing = Assert.Single(loaded.Drawings["SHFE.rb2701\n1d"]);
            Assert.Equal(ChartDrawingKind.TrendLine, drawing.Kind);
            Assert.Equal(3850, drawing.EndPrice);

            File.WriteAllText(path, "{ broken");
            Assert.Empty(store.Load().Drawings);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
