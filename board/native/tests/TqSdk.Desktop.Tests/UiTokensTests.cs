using System.Reflection;
using System.Text.RegularExpressions;
using TqSdk.Desktop;
using TqSdk.Ui;

namespace TqSdk.Desktop.Tests;

public sealed class UiTokensTests
{
    [Fact]
    public void FontScaleIsOrderedAndCompact()
    {
        Assert.True(UiTokens.Fonts.Micro < UiTokens.Fonts.Caption);
        Assert.True(UiTokens.Fonts.Caption < UiTokens.Fonts.Label);
        Assert.True(UiTokens.Fonts.Label < UiTokens.Fonts.Body);
        Assert.True(UiTokens.Fonts.Body < UiTokens.Fonts.Subtitle);
        Assert.True(UiTokens.Fonts.Subtitle < UiTokens.Fonts.Section);
        Assert.True(UiTokens.Fonts.Section < UiTokens.Fonts.Title);
        Assert.True(UiTokens.Fonts.Title <= UiTokens.Fonts.Price);
        Assert.True(UiTokens.Fonts.Price - UiTokens.Fonts.Micro <= 12);
    }

    [Fact]
    public void WindowAndControlSizesArePositive()
    {
        Assert.True(UiTokens.Sizes.WindowWidth >= UiTokens.Sizes.WindowMinWidth);
        Assert.True(UiTokens.Sizes.WindowHeight >= UiTokens.Sizes.WindowMinHeight);
        Assert.True(UiTokens.Sizes.ControlHeight >= UiTokens.Sizes.SmallControlHeight);
        Assert.True(UiTokens.Sizes.TableRowHeight >= UiTokens.Sizes.TableHeaderHeight);
        Assert.True(UiTokens.Sizes.ToolbarHeight > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PalettesUseSixDigitHex(bool light)
    {
        var palette = light ? UiTokens.Light : UiTokens.Dark;
        var pattern = new Regex("^#[0-9a-fA-F]{6}$");
        foreach (var property in typeof(UiPalette).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var value = property.GetValue(palette) as string;
            Assert.False(string.IsNullOrWhiteSpace(value), property.Name);
            Assert.Matches(pattern, value!);
        }
    }

    [Fact]
    public void OptionDefaultsComeFromTokens()
    {
        var state = new OptionsPageState();
        Assert.Equal(UiTokens.OptionsPage.TopRatio, state.TopRatio);
        Assert.Equal(UiTokens.OptionsPage.PayoffWidth, state.QuoteWidth);
        Assert.Equal(UiTokens.OptionsPage.ChartRatio, state.ChartRatio);
        Assert.Equal(UiTokens.OptionsPage.PeriodIndex, state.PeriodIndex);
        Assert.Equal(UiTokens.OptionsPage.PayoffRange, state.PayoffRange);
        Assert.Equal(UiTokens.OptionsPage.PayoffIv, state.PayoffIv);
        Assert.Equal(UiTokens.OptionsPage.PayoffDays, state.PayoffDays);
    }

    [Fact]
    public void InitialLayoutsHaveStableIdentityAndRoundTrip()
    {
        var main = InitialLayouts.MainTradePage();
        Assert.Equal(UiTokens.Layout.MainTradePageId, main.Id);
        Assert.NotNull(main.Root);
        var restoredMain = TqSdk.Layout.PageLayout.FromJson(main.ToJson());
        Assert.Equal(main.Id, restoredMain?.Id);

        var right = InitialLayouts.TradeRightPage();
        Assert.Equal(UiTokens.Layout.TradeRightPageId, right.Id);
        Assert.NotNull(right.Root);
    }
}
