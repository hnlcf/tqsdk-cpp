using TqSdk.MarketData.Client;

namespace TqSdk.Desktop.Tests;

public sealed class OptionComboTests
{
    [Fact]
    public void PlannerBuildsLongAndShortLegsAtTouchPrices()
    {
        OptionComboLeg[] legs =
        [
            new("CFFEX.IO2601-C-4000", IsLong: true, Quantity: 2),
            new("CFFEX.IO2601-P-4000", IsLong: false, Quantity: 3),
        ];
        QuoteSnapshot? Quote(string id) => new()
        {
            AskPrice1 = id.Contains("-C-", StringComparison.Ordinal) ? 12.5 : 30.0,
            BidPrice1 = id.Contains("-C-", StringComparison.Ordinal) ? 12.0 : 29.5,
        };

        var plan = OptionComboOrderPlanner.Build(legs, Quote, _ => "CFFEX");

        Assert.Null(plan.Error);
        Assert.Equal(2, plan.Orders.Count);
        Assert.Equal("BUY", plan.Orders[0].Direction);
        Assert.Equal(12.5, plan.Orders[0].LimitPrice);
        Assert.Equal(2, plan.Orders[0].Volume);
        Assert.Equal("BEST", plan.Orders[0].PriceType);
        Assert.Equal("SELL", plan.Orders[1].Direction);
        Assert.Equal(29.5, plan.Orders[1].LimitPrice);
        Assert.Equal(3, plan.Orders[1].Volume);
        Assert.All(plan.Orders, order =>
        {
            Assert.Equal("OPEN", order.Offset);
            Assert.Equal("CFFEX", order.ExchangeId);
        });
    }

    [Fact]
    public void PlannerRejectsWholeComboWhenOneLegHasNoPrice()
    {
        OptionComboLeg[] legs =
        [
            new("CFFEX.IO2601-C-4000", IsLong: true, Quantity: 1),
            new("CFFEX.IO2601-P-4000", IsLong: false, Quantity: 1),
        ];
        QuoteSnapshot? Quote(string id) => id.Contains("-C-", StringComparison.Ordinal)
            ? new QuoteSnapshot { AskPrice1 = 12.5 }
            : null;

        var plan = OptionComboOrderPlanner.Build(legs, Quote, _ => "CFFEX");

        Assert.NotNull(plan.Error);
        Assert.Empty(plan.Orders);
    }

    [Theory]
    [InlineData(true, true, 100, 5, 110, 50)]
    [InlineData(true, false, 100, 5, 110, -50)]
    [InlineData(false, true, 100, 4, 90, 60)]
    [InlineData(false, false, 100, 4, 90, -60)]
    public void ExpiryProfitRespectsLongAndShortDirection(
        bool isCall,
        bool isLong,
        double strike,
        double premium,
        double underlying,
        double expected)
    {
        var profit = OptionPayoffControl.ExpiryProfit(
            isCall, isLong, strike, premium, quantity: 1, underlying);

        Assert.Equal(expected, profit, precision: 6);
    }
}
