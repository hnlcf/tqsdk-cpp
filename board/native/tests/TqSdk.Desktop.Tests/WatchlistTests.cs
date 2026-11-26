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
    public void WatchlistStorePersistsMultipleTabs()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-watchlist-tabs-{Guid.NewGuid():N}.json");
        try
        {
            var store = new WatchlistStore(path);
            store.SaveState(new WatchlistState
            {
                Tabs =
                [
                    new WatchlistTabState
                    {
                        Id = "one",
                        Name = "自选 1",
                        Items = [new WatchlistEntry("SHFE.rb2701", "螺纹")],
                    },
                    new WatchlistTabState
                    {
                        Id = "two",
                        Name = "黑色",
                        Items =
                        [
                            new WatchlistEntry("DCE.i2701", "铁矿"),
                            new WatchlistEntry("DCE.j2701", "焦炭"),
                        ],
                    },
                ],
            });

            var restored = store.LoadState();
            Assert.Equal(2, restored.Tabs.Count);
            Assert.Equal("黑色", restored.Tabs[1].Name);
            Assert.Equal(["DCE.i2701", "DCE.j2701"], restored.Tabs[1].Items.Select(item => item.Symbol));
            Assert.Equal("SHFE.rb2701", store.Load()[0].Symbol);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WatchlistManagerAddsRenamesAndPersistsTabs()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tq-watchlist-manager-{Guid.NewGuid():N}.json");
        var tables = Path.Combine(Path.GetTempPath(), $"tq-watchlist-tables-{Guid.NewGuid():N}.json");
        try
        {
            var manager = new WatchlistManager(
                new WatchlistStore(path),
                new TqSdk.Table.TableLayoutStore(tables));
            var second = manager.AddTab("套利");
            second.Items.Add(new WatchItem("SHFE.rb2701", "螺纹"));
            Assert.True(manager.RenameTab(second, "黑色"));
            Assert.Equal(["SHFE.rb2701"], manager.AllSymbols);
            Assert.True(manager.RemoveTab(manager.Tabs[0]));
            Assert.False(manager.RemoveTab(manager.Tabs[0]));

            var restored = new WatchlistManager(
                new WatchlistStore(path),
                new TqSdk.Table.TableLayoutStore(tables));
            Assert.Single(restored.Tabs);
            Assert.Equal("黑色", restored.Tabs[0].Name);
            Assert.Equal("SHFE.rb2701", restored.Tabs[0].Items[0].Symbol);
        }
        finally
        {
            File.Delete(path);
            File.Delete(tables);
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
