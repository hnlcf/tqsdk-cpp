namespace TqSdk.Desktop.Tests;

public sealed class OrderTicketPlannerTests
{
    [Theory]
    [InlineData(false, 5, 10, 100, 100, "CLOSE", 5)]
    [InlineData(true, 5, 10, 100, 110, "CLOSETODAY", 5)]
    [InlineData(true, 50, 10, 100, 110, "CLOSEYESTERDAY", 50)]
    [InlineData(true, 200, 10, 100, 110, "CLOSEYESTERDAY", 100)]
    [InlineData(true, 200, 100, 10, 110, "CLOSETODAY", 100)]
    public void PlansCloseOffsetAndVolume(
        bool isShfe,
        long requested,
        long today,
        long yesterday,
        long total,
        string expectedOffset,
        long expectedVolume)
    {
        var plan = OrderTicketPlanner.PlanClose(isShfe, requested, today, yesterday, total);

        Assert.Equal(expectedOffset, plan.Offset);
        Assert.Equal(expectedVolume, plan.Volume);
    }

    [Theory]
    [InlineData(OrderTicketPlanner.LimitMode, "BUY", 10.0, 11.0, 10.5, "LIMIT", 10.5)]
    [InlineData(OrderTicketPlanner.CounterpartyMode, "BUY", 10.0, 11.0, 10.5, "LIMIT", 11.0)]
    [InlineData(OrderTicketPlanner.CounterpartyMode, "SELL", 10.0, 11.0, 10.5, "LIMIT", 10.0)]
    [InlineData(OrderTicketPlanner.MarketMode, "BUY", 10.0, 11.0, 10.5, "ANY", 0.0)]
    public void ResolvesPriceMode(
        int mode,
        string direction,
        double? bid,
        double? ask,
        double limit,
        string expectedType,
        double expectedPrice)
    {
        var resolved = OrderTicketPlanner.ResolvePrice(mode, direction, bid, ask, limit);

        Assert.NotNull(resolved);
        Assert.Equal(expectedType, resolved.Value.PriceType);
        Assert.Equal(expectedPrice, resolved.Value.Price);
    }

    [Fact]
    public void CounterpartyRequiresQuote()
    {
        Assert.Null(OrderTicketPlanner.ResolvePrice(
            OrderTicketPlanner.CounterpartyMode,
            "BUY",
            null,
            null,
            0));
    }
}
