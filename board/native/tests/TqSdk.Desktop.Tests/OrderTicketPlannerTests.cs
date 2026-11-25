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
}
