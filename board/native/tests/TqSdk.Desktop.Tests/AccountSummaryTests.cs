using TqSdk.Contracts;

namespace TqSdk.Desktop.Tests;

public sealed class AccountSummaryTests
{
    [Fact]
    public void NetExposureAggregatesLongShortAndTotalsWithoutMutatingAccounts()
    {
        var portfolio = new PortfolioResponseDto
        {
            Accounts = new Dictionary<string, PortfolioAccountDto>(StringComparer.Ordinal)
            {
                ["alpha"] = new()
                {
                    Label = "账户 A",
                    Positions =
                    [
                        new PositionSnapshotDto
                        {
                            InstrumentId = "SHFE.rb2701",
                            VolumeLong = 2,
                            VolumeShort = 0,
                            FloatProfit = 100,
                            Margin = 200,
                            LastPrice = 3800,
                        },
                    ],
                },
                ["beta"] = new()
                {
                    Label = "账户 B",
                    Positions =
                    [
                        new PositionSnapshotDto
                        {
                            InstrumentId = "SHFE.rb2701",
                            VolumeLong = 0,
                            VolumeShort = 1,
                            FloatProfit = -50,
                            Margin = 100,
                            LastPrice = 3790,
                        },
                        new PositionSnapshotDto
                        {
                            InstrumentId = "DCE.i2701",
                            VolumeLong = 3,
                            VolumeShort = 0,
                            FloatProfit = 30,
                            Margin = 75,
                            LastPrice = 800,
                        },
                    ],
                },
            },
        };

        var rows = AccountSummaryMath.BuildNetPositions(portfolio);

        Assert.Equal(2, rows.Count);
        var iron = Assert.Single(rows, row => row.InstrumentId == "DCE.i2701");
        Assert.Equal(3, iron.Net);
        Assert.Equal(30, iron.FloatProfit);
        var rebar = Assert.Single(rows, row => row.InstrumentId == "SHFE.rb2701");
        Assert.Equal(2, rebar.VolumeLong);
        Assert.Equal(1, rebar.VolumeShort);
        Assert.Equal(1, rebar.Net);
        Assert.Equal(50, rebar.FloatProfit);
        Assert.Equal(300, rebar.Margin);
        Assert.Equal(2, portfolio.Accounts["alpha"].Positions[0].VolumeLong);
        Assert.Equal(1, portfolio.Accounts["beta"].Positions[0].VolumeShort);
    }

    [Fact]
    public void NetExposureGroupFilterOnlyAggregatesSelectedAccounts()
    {
        var portfolio = new PortfolioResponseDto
        {
            Accounts = new Dictionary<string, PortfolioAccountDto>(StringComparer.Ordinal)
            {
                ["alpha"] = new()
                {
                    Positions =
                    [
                        new PositionSnapshotDto
                        {
                            InstrumentId = "SHFE.rb2701",
                            VolumeLong = 2,
                            Margin = 200,
                        },
                    ],
                },
                ["beta"] = new()
                {
                    Positions =
                    [
                        new PositionSnapshotDto
                        {
                            InstrumentId = "SHFE.rb2701",
                            VolumeShort = 1,
                            Margin = 100,
                        },
                    ],
                },
            },
        };

        var rows = AccountSummaryMath.BuildNetPositions(
            portfolio,
            new HashSet<string>(["beta"], StringComparer.Ordinal),
            "分组 B · 净敞口");

        var row = Assert.Single(rows);
        Assert.Equal("SHFE.rb2701", row.InstrumentId);
        Assert.Equal(0, row.VolumeLong);
        Assert.Equal(1, row.VolumeShort);
        Assert.Equal(-1, row.Net);
        Assert.Equal(100, row.Margin);
    }

    [Fact]
    public void NetExposureTreatsMissingValuesAsZeroAndSkipsNullSums()
    {
        var portfolio = new PortfolioResponseDto
        {
            Accounts = new Dictionary<string, PortfolioAccountDto>(StringComparer.Ordinal)
            {
                ["alpha"] = new()
                {
                    Positions =
                    [
                        new PositionSnapshotDto { InstrumentId = "SHFE.rb2701" },
                    ],
                },
            },
        };

        var row = Assert.Single(AccountSummaryMath.BuildNetPositions(portfolio));

        Assert.Equal(0, row.Net);
        Assert.Null(row.FloatProfit);
        Assert.Null(row.Margin);
    }
}
