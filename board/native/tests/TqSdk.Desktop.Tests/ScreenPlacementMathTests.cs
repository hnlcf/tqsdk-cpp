using Avalonia;

namespace TqSdk.Desktop.Tests;

public sealed class ScreenPlacementMathTests
{
    private static readonly PixelRect Primary = new(0, 0, 1920, 1040);
    private static readonly PixelRect Left = new(-1920, 0, 1920, 1040);
    private static readonly PixelRect Top = new(0, -1080, 1920, 1080);

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void KeepsWindowOnSecondaryDisplayAtEveryScale(double scaling)
    {
        var position = new PixelPoint(-1700, 120);
        var result = ScreenPlacementMath.Clamp(
            position, 1400, 900, scaling, [Primary, Left], Primary);
        Assert.Equal(position, result);
    }

    [Fact]
    public void ClampsWindowThatOnlyHasTinySliceOnScreen()
    {
        var result = ScreenPlacementMath.Clamp(
            new PixelPoint(-1380, 0), 1400, 900, 1.0, [Primary], Primary);
        Assert.Equal(-1320, result.X);
    }

    [Fact]
    public void CentersOffscreenWindowOnPrimaryUsingScaledPixelSize()
    {
        var result = ScreenPlacementMath.Clamp(
            new PixelPoint(9000, 9000), 1400, 900, 2.0, [Primary], Primary);
        Assert.Equal(0, result.X);
        Assert.Equal(0, result.Y);
    }

    [Fact]
    public void PreservesWindowOnDisplayAbovePrimary()
    {
        var result = ScreenPlacementMath.Clamp(
            new PixelPoint(-300, -950), 1400, 900, 1.5, [Primary, Top], Primary);
        Assert.Equal(new PixelPoint(-300, -950), result);
    }

    [Fact]
    public void NoScreensLeavesPositionUntouched()
    {
        var position = new PixelPoint(42, 43);
        Assert.Equal(
            position,
            ScreenPlacementMath.Clamp(position, 800, 600, 1.0, [], null));
    }
}
