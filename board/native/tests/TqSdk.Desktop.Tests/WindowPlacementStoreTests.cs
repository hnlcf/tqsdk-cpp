namespace TqSdk.Desktop.Tests;

public sealed class WindowPlacementStoreTests
{
    [Fact]
    public void RoundTripsWindowGeometry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-window-{Guid.NewGuid():N}.json");
        try
        {
            var store = new WindowPlacementStore(path);
            store.Save(new WindowPlacement
            {
                X = 240,
                Y = 120,
                Width = 1440,
                Height = 900,
                State = "Normal",
            });

            var restored = new WindowPlacementStore(path).Load();

            Assert.NotNull(restored);
            Assert.Equal(240, restored.X);
            Assert.Equal(120, restored.Y);
            Assert.Equal(1440, restored.Width);
            Assert.Equal(900, restored.Height);
            Assert.Equal("Normal", restored.State);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
