using TqSdk.Indicators;

namespace TqSdk.Indicators.Tests;

public sealed class IndicatorTests
{
    [Fact]
    public void SmaUsesNaNWarmupAndRollingWindow()
    {
        var values = Sma.Calculate(3, new[] { 1.0, 2.0, 3.0, 4.0, 5.0 });

        Assert.True(double.IsNaN(values[0]));
        Assert.True(double.IsNaN(values[1]));
        Assert.Equal(2.0, values[2], 10);
        Assert.Equal(3.0, values[3], 10);
        Assert.Equal(4.0, values[4], 10);
    }

    [Fact]
    public void EmaSeedsWithSmaAndAppliesSmoothing()
    {
        var values = Ema.Calculate(3, new[] { 1.0, 2.0, 3.0, 4.0 });

        Assert.True(double.IsNaN(values[0]));
        Assert.True(double.IsNaN(values[1]));
        Assert.Equal(2.0, values[2], 10);
        Assert.Equal(3.0, values[3], 10);
    }

    [Fact]
    public void BollingerBandsCollapseOnConstantSeries()
    {
        var bands = Bollinger.Calculate(3, 2.0, new[] { 10.0, 10.0, 10.0, 10.0 });

        for (var index = 2; index < bands.Middle.Length; index++)
        {
            Assert.Equal(10.0, bands.Middle[index], 10);
            Assert.Equal(10.0, bands.Upper[index], 10);
            Assert.Equal(10.0, bands.Lower[index], 10);
        }
    }

    [Fact]
    public void RsiReturnsHundredForMonotonicRise()
    {
        var values = Rsi.Calculate(3, new[] { 1.0, 2.0, 3.0, 4.0, 5.0 });

        Assert.True(double.IsNaN(values[2]));
        Assert.Equal(100.0, values[3], 10);
        Assert.Equal(100.0, values[4], 10);
    }

    [Fact]
    public void AtrUsesWilderSmoothing()
    {
        var values = Atr.Calculate(
            2,
            new[] { 10.0, 11.0, 12.0 },
            new[] { 9.0, 10.0, 11.0 },
            new[] { 9.5, 10.5, 11.5 });

        Assert.True(double.IsNaN(values[0]));
        Assert.True(double.IsNaN(values[1]));
        Assert.Equal(1.5, values[2], 10);
    }

    [Fact]
    public void DonchianChannelTracksRollingHighAndLow()
    {
        var channel = Donchian.Calculate(
            3,
            new[] { 1.0, 2.0, 3.0, 2.0, 1.0 },
            new[] { 0.0, 1.0, 2.0, 1.0, 0.0 });

        Assert.True(double.IsNaN(channel.Upper[1]));
        Assert.Equal(3.0, channel.Upper[2]);
        Assert.Equal(0.0, channel.Lower[2]);
        Assert.Equal(1.5, channel.Middle[2]);
        Assert.Equal(3.0, channel.Upper[4]);
        Assert.Equal(0.0, channel.Lower[4]);
    }

    [Fact]
    public void MacdOutputsAlignedSeries()
    {
        var result = Macd.Calculate(2, 3, 2, new[] { 1.0, 2.0, 3.0, 4.0, 5.0, 6.0 });

        Assert.Equal(6, result.Dif.Length);
        Assert.Equal(6, result.Dea.Length);
        Assert.Equal(6, result.Histogram.Length);
        var last = result.Histogram.Length - 1;
        Assert.True(double.IsFinite(result.Dif[last]));
        Assert.True(double.IsFinite(result.Dea[last]));
        Assert.Equal(result.Dif[last] - result.Dea[last], result.Histogram[last], 10);
    }

    [Fact]
    public void InvalidPeriodIsRejected()
    {
        Assert.Throws<ArgumentException>(() => Sma.Calculate(0, new[] { 1.0 }));
        Assert.Throws<ArgumentException>(() => Ema.Calculate(-1, new[] { 1.0 }));
    }
}
