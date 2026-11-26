namespace TqSdk.Desktop.Tests;

public sealed class MarketColumnStoreTests
{
    [Fact]
    public void RoundTripsColumnWidths()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-market-columns-{Guid.NewGuid():N}.json");
        try
        {
            var store = new MarketColumnStore(path);
            store.Save("tape", [80, 132, 90]);
            var restored = new MarketColumnStore(path).Load("tape", [1, 2, 3]);
            Assert.Equal([80d, 132d, 90d], restored);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
