using TqSdk.Contracts;

namespace TqSdk.Desktop.Tests;

public sealed class OptionTermStructureTests
{
    [Fact]
    public void UsesAtmCallPutAverageAndOrdersExpiries()
    {
        var surface = new OptionSurfaceResponseDto
        {
            Underlying = "CSI.000300",
            Spot = 4000,
            Expiries =
            [
                new OptionSurfaceExpiryDto
                {
                    ExpireDatetime = 1_800_000_000,
                    TimeToExpiry = 0.25,
                    AtmStrike = 4000,
                    Rows =
                    [
                        new OptionSurfaceRowDto
                        {
                            Strike = 3900,
                            ImpliedVolatility = 0.30,
                        },
                        new OptionSurfaceRowDto
                        {
                            Strike = 4000,
                            ImpliedVolatility = 0.20,
                        },
                        new OptionSurfaceRowDto
                        {
                            Strike = 4000,
                            ImpliedVolatility = 0.24,
                        },
                    ],
                },
                new OptionSurfaceExpiryDto
                {
                    ExpireDatetime = 1_700_000_000,
                    TimeToExpiry = 0.05,
                    AtmStrike = 4000,
                    Rows =
                    [
                        new OptionSurfaceRowDto
                        {
                            Strike = 4000,
                            ImpliedVolatility = 0.18,
                        },
                    ],
                },
            ],
        };

        var points = OptionTermStructureWindow.BuildPoints(surface);

        Assert.Equal(2, points.Count);
        Assert.Equal(1_700_000_000, points[0].ExpireDatetime);
        Assert.Equal(0.18, points[0].ImpliedVolatility, precision: 6);
        Assert.Equal(4000, points[1].AtmStrike);
        Assert.Equal(0.22, points[1].ImpliedVolatility, precision: 6);
    }
}
