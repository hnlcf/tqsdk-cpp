using TqSdk.MarketData.Client;

namespace TqSdk.Desktop.Tests;

public sealed class WatchlistTests
{
    [Fact]
    public void WatchlistStoreRoundTripsOrder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-watchlist-{Guid.NewGuid():N}.json");
        try
        {
            var store = new WatchlistStore(path);
            store.Save(
            [
                new WatchItem("SHFE.rb2701", "螺纹"),
                new WatchItem("DCE.m2701", "豆粕"),
            ]);
            var restored = store.Load();

            Assert.Equal(2, restored.Count);
            Assert.Equal("SHFE.rb2701", restored[0].Symbol);
            Assert.Equal("DCE.m2701", restored[1].Symbol);
            Assert.Equal("豆粕", restored[1].Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WatchItemFormatsDetailedQuoteColumns()
    {
        var item = new WatchItem("SHFE.rb2701", "螺纹");
        item.Update(new QuoteSnapshot
        {
            Symbol = "SHFE.rb2701",
            LastPrice = 3_100,
            PreSettlement = 3_000,
            Volume = 12_345,
            OpenInterest = 500_000,
            PreOpenInterest = 498_000,
            PriceDecs = 0,
        });

        Assert.Equal("3100", item.Last);
        Assert.Equal("+100", item.Delta);
        Assert.Equal("+3.33%", item.Change);
        Assert.Equal("12,345", item.Volume);
        Assert.Equal("500,000", item.OpenInterest);
        Assert.Equal("+2000", item.OiChange);
    }
}
