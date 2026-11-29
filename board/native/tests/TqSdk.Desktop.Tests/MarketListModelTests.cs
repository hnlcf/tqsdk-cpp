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
        Assert.Equal(88.2, row.LastSort);
        Assert.Equal(1234, row.OpenInterestSort);
        Assert.Equal(0.12, row.MarginRateSort);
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
            PreSettlement = 80,
            Volume = 12,
            OpenInterest = 100,
        });
        row.SetAnalytics(new OptionAnalyticsRowDto
        {
            InstrumentId = "CFFEX.IO2612-C-4000",
            ImpliedVolatility = 0.2,
            Greeks = new OptionGreeksDto { Delta = 0.5, Gamma = 0.6214, Theta = -165.1, Vega = 1332.941 },
        });

        Assert.Equal("88.2", row.Last);
        Assert.Equal("+10.25%", row.Change);
        Assert.Equal("20.00%", row.Iv);
        Assert.Equal("0.500", row.Delta);
        Assert.Equal("0.621", row.Gamma);
        Assert.Equal("-165.100", row.Theta);
        Assert.Equal("1332.9", row.Vega);
        Assert.Equal("88.0", row.Bid);
        Assert.Equal("88.4", row.Ask);
        Assert.Equal("12", row.Volume);
        Assert.Equal("100", row.OpenInterest);
    }
}
