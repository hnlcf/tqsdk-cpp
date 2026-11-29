using TqSdk.Catalog;
using TqSdk.Contracts;
using Xunit;

namespace TqSdk.Desktop.Tests;

public sealed class GlobalSearchTests
{
    [Theory]
    [InlineData("账户", "AccountManager")]
    [InlineData("资金汇总", "AccountSummary")]
    [InlineData("结算", "Settlement")]
    [InlineData("银期转账", "Transfer")]
    [InlineData("期权", "OptionsPage")]
    [InlineData("下单", "TradePage")]
    [InlineData("account", "AccountManager")]
    [InlineData("settlement", "Settlement")]
    [InlineData("transfer", "Transfer")]
    [InlineData("options", "OptionsPage")]
    public void MatchesChineseAndEnglishCommands(string query, string expected)
    {
        var matches = GlobalSearchCatalog.MatchCommands(query);

        Assert.Contains(matches, entry => entry.Route == Enum.Parse<GlobalSearchRoute>(expected));
        Assert.All(matches, entry => Assert.True(entry.IsCommand));
    }

    [Theory]
    [InlineData("rb")]
    [InlineData("i")]
    [InlineData("rb2701")]
    [InlineData("不存在")]
    public void DoesNotHijackInstrumentQueries(string query)
    {
        Assert.Empty(GlobalSearchCatalog.MatchCommands(query));
    }

    [Fact]
    public void InstrumentEntriesKeepSearchMetadata()
    {
        var result = new InstrumentSearchResult(
            new InstrumentDto
            {
                InstrumentId = "SHFE.rb2701",
                Name = "螺纹钢2701",
                ExchangeId = "SHFE",
                ProductName = "螺纹钢",
            },
            96,
            "instrument_id");

        var entry = GlobalSearchEntry.FromInstrument(result);

        Assert.False(entry.IsCommand);
        Assert.Equal(GlobalSearchRoute.Instrument, entry.Route);
        Assert.Equal("SHFE.rb2701", entry.Title);
        Assert.Equal("螺纹钢2701", entry.Subtitle);
        Assert.Equal("螺纹钢", entry.Tag);
        Assert.Same(result, entry.Instrument);
    }
}
