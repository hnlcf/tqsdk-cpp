namespace TqSdk.Desktop.Tests;

public sealed class AccountReconnectScheduleTests
{
    [Theory]
    [InlineData(8, 30, "08:30")]
    [InlineData(20, 30, "20:30")]
    public void TriggersOnDayAndNightOpen(int hour, int minute, string expected)
    {
        var now = new DateTimeOffset(2026, 11, 29, hour, minute, 5, TimeSpan.FromHours(8));
        Assert.Equal(expected, AccountReconnectSchedule.SlotAt(now));
    }

    [Theory]
    [InlineData(8, 29)]
    [InlineData(8, 31)]
    [InlineData(19, 30)]
    [InlineData(21, 30)]
    public void DoesNotTriggerOutsideConfiguredMinutes(int hour, int minute)
    {
        var now = new DateTimeOffset(2026, 11, 29, hour, minute, 0, TimeSpan.FromHours(8));
        Assert.Null(AccountReconnectSchedule.SlotAt(now));
    }

    [Fact]
    public void SlotKeyIsStableForOneMinuteAndChangesWithSlot()
    {
        var morning = new DateTimeOffset(2026, 11, 29, 8, 30, 1, TimeSpan.FromHours(8));
        var evening = new DateTimeOffset(2026, 11, 29, 20, 30, 59, TimeSpan.FromHours(8));
        Assert.Equal("20261129-08:30", AccountReconnectSchedule.Key(morning, "08:30"));
        Assert.Equal("20261129-20:30", AccountReconnectSchedule.Key(evening, "20:30"));
    }
}
