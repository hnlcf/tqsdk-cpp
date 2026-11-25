using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop.Tests;

public sealed class MarketListModelTests
{
    [Fact]
    public void ContractRowFormatsExpiryClassAndPrice()
    {
        var instrument = new InstrumentDto
        {
            InstrumentId = "CFFEX.IO2612-C-4000",
            Name = "IO2612-C-4000",
            ExchangeId = "CFFEX",
            ProductName = "沪深300指数期权",
            ClassName = "OPTION",
            ExpireDatetime = 1_797_577_200,
            LastPrice = 88.2,
            OpenInterest = 1234,
            MarginRate = 0.12,
            PriceDecs = 1,
        };

        var row = ContractRow.From(instrument, null, 1);

        Assert.Equal("期权", row.ClassText);
        Assert.Equal("88.2", row.LastText);
        Assert.Equal("1,234", row.OpenInterestText);
        Assert.Equal("12.00%", row.MarginRateText);
        Assert.Equal("2026-12-18", row.ExpireText);
    }

    [Fact]
    public void OptionRowUpdatesFromQuote()
    {
        var row = new OptionRow("CFFEX.IO2612-C-4000", 4000, 1);
        row.Update(new QuoteSnapshot
        {
            Symbol = "CFFEX.IO2612-C-4000",
            LastPrice = 88.2,
            BidPrice1 = 88.0,
            AskPrice1 = 88.4,
            Volume = 12,
            OpenInterest = 100,
        });

        Assert.Equal("88.2", row.Last);
        Assert.Equal("88.0", row.Bid);
        Assert.Equal("88.4", row.Ask);
        Assert.Equal("12", row.Volume);
        Assert.Equal("100", row.OpenInterest);
    }
}
