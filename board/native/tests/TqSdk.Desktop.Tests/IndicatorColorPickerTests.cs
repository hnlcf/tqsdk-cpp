using TqSdk.Ui;

namespace TqSdk.Desktop.Tests;

public sealed class IndicatorColorPickerTests
{
    [Fact]
    public void NormalizesHexAndPalette()
    {
        Assert.Equal("#FF0000", IndicatorColorPicker.NormalizeHex("#ff0000"));
        Assert.Equal("#00FF00", IndicatorColorPicker.NormalizeHex("00ff00"));
        Assert.Null(IndicatorColorPicker.NormalizeHex("#abc"));
        Assert.Null(IndicatorColorPicker.NormalizeHex("#GG0000"));
        Assert.Null(IndicatorColorPicker.NormalizeHex(""));

        Assert.Equal(12, UiTokens.Indicators.Palette.Length);
        Assert.All(
            UiTokens.Indicators.Palette,
            token => Assert.NotNull(IndicatorColorPicker.NormalizeHex(token.Hex)));
        Assert.Contains(UiTokens.Indicators.Palette, token => token.Name == "赤");
        Assert.Contains(UiTokens.Indicators.Palette, token => token.Name == "紫");
    }
}
