using System.Text.Json;
using TqSdk.Contracts;

namespace TqSdk.MarketData.Client.Tests;

public sealed class TradingStatusContractTests
{
    [Fact]
    public void ParsesNodeTradingAndHolidayStatus()
    {
        var status = JsonSerializer.Deserialize(
            """
            {
              "phase": "closed",
              "trading": false,
              "expected_disconnect": true,
              "trading_day": "20261129",
              "session": "closed",
              "updated_at_ns": 1795922681526030651
            }
            """,
            ContractsJsonContext.Default.TradingStatusDto);
        Assert.NotNull(status);
        Assert.Equal("closed", status!.Phase);
        Assert.False(status.Trading);
        Assert.True(status.ExpectedDisconnect);
        Assert.Equal("20261129", status.TradingDay);
        Assert.Equal(1795922681526030651, status.UpdatedAtNs);

        var holiday = JsonSerializer.Deserialize(
            """
            {"enabled":true,"loaded":true,"source":"holiday.json","dates":449,"version":2}
            """,
            ContractsJsonContext.Default.HolidayStatusDto);
        Assert.NotNull(holiday);
        Assert.True(holiday!.Loaded);
        Assert.Equal(449, holiday.Dates);
        Assert.Equal(2, holiday.Version);
    }
}
