using TqSdk.Desktop;
using TqSdk.Ui;

namespace TqSdk.Desktop.Tests;

public sealed class OptionsPageLayoutTests
{
    [Fact]
    public void PayoffWidthClampKeepsQuoteReadable()
    {
        Assert.Equal(240, MainWindow.ClampPayoffWidth(100, 3_000));
        Assert.Equal(500, MainWindow.ClampPayoffWidth(500, 3_059));
        Assert.Equal(1_600, MainWindow.ClampPayoffWidth(3_000, 3_059));
    }

    [Fact]
    public void PayoffWidthClampLeavesMinQuoteWidthOnNarrowWindow()
    {
        var max = 1_200 - 4 - UiTokens.OptionsPage.MinQuoteWidth;

        Assert.Equal(max, MainWindow.ClampPayoffWidth(700, 1_200));
        Assert.Equal(
            240,
            MainWindow.ClampPayoffWidth(700, 1_000));
    }

    [Fact]
    public void DefaultRatioIsThreeToOne()
    {
        var total = 3_059.0 - 4;
        var payoff = total / (UiTokens.OptionsPage.QuoteToPayoffRatio + 1);

        Assert.Equal(763.75, payoff, 3);
        Assert.Equal(0, UiTokens.OptionsPage.PayoffWidth);
    }
}
