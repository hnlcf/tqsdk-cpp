namespace TqSdk.Desktop.Tests;

public sealed class IndicatorSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "tqsdk-indicator-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void DefaultsAreUnchangedAfterNormalize()
    {
        var normalized = IndicatorSettings.Default.Normalized();

        Assert.Equal(IndicatorSettings.Default, normalized);
        Assert.Equal(20, normalized.EmaFast);
        Assert.Equal(60, normalized.EmaSlow);
        Assert.Equal(2.0, normalized.BollMultiplier);
    }

    [Fact]
    public void NormalizeOrdersFastAndSlowPeriods()
    {
        var normalized = new IndicatorSettings
        {
            EmaFast = 60,
            EmaSlow = 20,
            MacdFast = 26,
            MacdSlow = 12,
        }.Normalized();

        Assert.Equal(20, normalized.EmaFast);
        Assert.Equal(60, normalized.EmaSlow);
        Assert.Equal(12, normalized.MacdFast);
        Assert.Equal(26, normalized.MacdSlow);
    }

    [Fact]
    public void NormalizeSeparatesEqualPeriodsAtBounds()
    {
        var equal = new IndicatorSettings { EmaFast = 20, EmaSlow = 20 }.Normalized();
        Assert.Equal((20, 21), (equal.EmaFast, equal.EmaSlow));

        var atMax = new IndicatorSettings
        {
            EmaFast = 500,
            EmaSlow = 500,
            MacdFast = 500,
            MacdSlow = 500,
        }.Normalized();
        Assert.Equal((499, 500), (atMax.EmaFast, atMax.EmaSlow));
        Assert.Equal((499, 500), (atMax.MacdFast, atMax.MacdSlow));
    }

    [Fact]
    public void NormalizeClampsPeriodsAndMultiplier()
    {
        var normalized = new IndicatorSettings
        {
            EmaFast = -5,
            EmaSlow = 999,
            BollPeriod = 0,
            BollMultiplier = 99,
            RsiPeriod = 0,
            MacdSignal = 999,
            AtrPeriod = -1,
        }.Normalized();

        Assert.Equal(1, normalized.EmaFast);
        Assert.Equal(500, normalized.EmaSlow);
        Assert.Equal(1, normalized.BollPeriod);
        Assert.Equal(10.0, normalized.BollMultiplier);
        Assert.Equal(1, normalized.RsiPeriod);
        Assert.Equal(500, normalized.MacdSignal);
        Assert.Equal(1, normalized.AtrPeriod);
    }

    [Fact]
    public void StoreRoundTripsAndNormalizes()
    {
        var path = Path.Combine(_root, "indicators.json");
        var store = new IndicatorSettingsStore(path);
        var settings = new IndicatorSettings
        {
            EmaFast = 10,
            EmaSlow = 30,
            BollPeriod = 15,
            BollMultiplier = 1.5,
            RsiPeriod = 9,
            MacdFast = 8,
            MacdSlow = 21,
            MacdSignal = 5,
            AtrPeriod = 10,
        };

        store.Save(settings);

        Assert.True(File.Exists(path));
        Assert.Equal(settings, new IndicatorSettingsStore(path).Load());
    }

    [Fact]
    public void CorruptStoreFallsBackToDefaults()
    {
        var path = Path.Combine(_root, "indicators.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, "{ not json");

        Assert.Equal(IndicatorSettings.Default, new IndicatorSettingsStore(path).Load());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
