using TqSdk.Desktop;

namespace TqSdk.Desktop.Tests;

public sealed class OptionsPageStateTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "tqsdk-options-" + Guid.NewGuid().ToString("N"));

    public OptionsPageStateTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup is best effort.
        }
    }

    [Fact]
    public void NormalizedClampsOutOfRangeValues()
    {
        var state = new OptionsPageState
        {
            TopRatio = 0.1,
            QuoteWidth = 200,
            ChartRatio = 0.99,
            PeriodIndex = 42,
            StrikeRange = 999,
            PayoffRange = -5,
            PayoffIv = 9000,
            PayoffDays = -1,
        }.Normalized();

        Assert.Equal(0.25, state.TopRatio);
        Assert.Equal(240, state.QuoteWidth);
        Assert.Equal(0.75, state.ChartRatio);
        Assert.Equal(5, state.PeriodIndex);
        Assert.Equal(120, state.StrikeRange);
        Assert.Equal(5, state.PayoffRange);
        Assert.Equal(500, state.PayoffIv);
        Assert.Equal(0, state.PayoffDays);
        Assert.Equal(3, state.SchemaVersion);
    }

    [Fact]
    public void NormalizedKeepsAutoWidthAndCapsLargeWidth()
    {
        Assert.Equal(0, new OptionsPageState { QuoteWidth = 0 }.Normalized().QuoteWidth);
        Assert.Equal(0, new OptionsPageState { QuoteWidth = double.NaN }.Normalized().QuoteWidth);
        Assert.Equal(1600, new OptionsPageState { QuoteWidth = 9000 }.Normalized().QuoteWidth);
    }

    [Fact]
    public void SavesAndRestoresAllFields()
    {
        var path = Path.Combine(_directory, "options-page.json");
        var store = new OptionsPageStateStore(path);
        store.Save(new OptionsPageState
        {
            TopRatio = 0.55,
            QuoteWidth = 420,
            ChartRatio = 0.4,
            Exchange = "DCE",
            Product = "m",
            Underlying = "DCE.m2701",
            PeriodIndex = 3,
            StrikeRange = 30,
            ShowGreeks = false,
            OptionColumns = ["last", "change", "iv", "volume", "oi", "delta", "gamma", "theta", "vega"],
            HiddenOptionColumns = ["vega", "theta"],
            CompactRows = true,
            PayoffRange = 12,
            PayoffIv = 28,
            PayoffDays = 45,
            SelectedLegs =
            [
                new OptionLegState { InstrumentId = "CFFEX.IO2612-C-3900", IsLong = true, Quantity = 2 },
                new OptionLegState { InstrumentId = "CFFEX.IO2612-P-3900", IsLong = false, Quantity = 3 },
            ],
        });

        var loaded = new OptionsPageStateStore(path).Load();

        Assert.Equal(0.55, loaded.TopRatio, 3);
        Assert.Equal(420, loaded.QuoteWidth, 3);
        Assert.Equal(0.4, loaded.ChartRatio, 3);
        Assert.Equal("DCE", loaded.Exchange);
        Assert.Equal("m", loaded.Product);
        Assert.Equal("DCE.m2701", loaded.Underlying);
        Assert.Equal(3, loaded.PeriodIndex);
        Assert.Equal(30, loaded.StrikeRange);
        Assert.False(loaded.ShowGreeks);
        Assert.Equal("last", loaded.OptionColumns[0]);
        Assert.Equal("vega", loaded.OptionColumns[^1]);
        Assert.Contains("vega", loaded.HiddenOptionColumns);
        Assert.Contains("theta", loaded.HiddenOptionColumns);
        Assert.True(loaded.CompactRows);
        Assert.Equal(12, loaded.PayoffRange, 3);
        Assert.Equal(28, loaded.PayoffIv, 3);
        Assert.Equal(45, loaded.PayoffDays, 3);
        Assert.Equal(2, loaded.SelectedLegs.Count);
        Assert.Equal("CFFEX.IO2612-C-3900", loaded.SelectedLegs[0].InstrumentId);
        Assert.True(loaded.SelectedLegs[0].IsLong);
        Assert.Equal(2, loaded.SelectedLegs[0].Quantity);
        Assert.Equal("CFFEX.IO2612-P-3900", loaded.SelectedLegs[1].InstrumentId);
        Assert.False(loaded.SelectedLegs[1].IsLong);
        Assert.Equal(3, loaded.SelectedLegs[1].Quantity);
    }

    [Fact]
    public void NormalizedRepairsColumnsAndMigratesGreekToggle()
    {
        var state = new OptionsPageState
        {
            SchemaVersion = 2,
            ShowGreeks = false,
            OptionColumns = ["last", "bogus", "last", "iv"],
            HiddenOptionColumns = ["iv", "bogus"],
        }.Normalized();

        Assert.Equal(OptionsPageState.DefaultOptionColumns.Length, state.OptionColumns.Count);
        Assert.Equal("last", state.OptionColumns[0]);
        Assert.Equal("iv", state.OptionColumns[1]);
        Assert.Equal(OptionsPageState.DefaultOptionColumns.Length,
            state.OptionColumns.Distinct().Count());
        Assert.Contains("vega", state.HiddenOptionColumns);
        Assert.Contains("delta", state.HiddenOptionColumns);
        Assert.Contains("iv", state.HiddenOptionColumns);
        Assert.DoesNotContain("bogus", state.HiddenOptionColumns);
    }

    [Fact]
    public void NormalizedDeduplicatesAndClampsSelectedLegs()
    {
        var state = new OptionsPageState
        {
            SelectedLegs =
            [
                new OptionLegState { InstrumentId = " CFFEX.IO2612-C-3900 ", IsLong = true, Quantity = 0 },
                new OptionLegState { InstrumentId = "CFFEX.IO2612-C-3900", IsLong = false, Quantity = 99 },
                new OptionLegState { InstrumentId = "   ", IsLong = true, Quantity = 5 },
                new OptionLegState { InstrumentId = "CFFEX.IO2612-P-3900", IsLong = false, Quantity = 1200 },
            ],
        }.Normalized();

        Assert.Equal(2, state.SelectedLegs.Count);
        Assert.Equal("CFFEX.IO2612-C-3900", state.SelectedLegs[0].InstrumentId);
        Assert.True(state.SelectedLegs[0].IsLong);
        Assert.Equal(1, state.SelectedLegs[0].Quantity);
        Assert.Equal("CFFEX.IO2612-P-3900", state.SelectedLegs[1].InstrumentId);
        Assert.Equal(999, state.SelectedLegs[1].Quantity);
    }

    [Fact]
    public void CorruptFileFallsBackToDefaults()
    {
        var path = Path.Combine(_directory, "broken.json");
        File.WriteAllText(path, "{ not json");

        var loaded = new OptionsPageStateStore(path).Load();

        Assert.Equal(new OptionsPageState().TopRatio, loaded.TopRatio);
        Assert.Equal(0, loaded.PeriodIndex);
        Assert.Null(loaded.Underlying);
    }

    [Fact]
    public void MissingFileYieldsAutoWidthDefaults()
    {
        var loaded = new OptionsPageStateStore(Path.Combine(_directory, "none.json")).Load();

        Assert.Equal(0.6, loaded.TopRatio, 3);
        Assert.Equal(0, loaded.QuoteWidth, 3);
        Assert.Equal(0.5, loaded.ChartRatio, 3);
        Assert.Equal(3, loaded.SchemaVersion);
        Assert.NotEmpty(loaded.OptionColumns);
    }

    [Fact]
    public void LegacyStateMigratesFixedWidthToAuto()
    {
        var path = Path.Combine(_directory, "legacy.json");
        File.WriteAllText(path, """
            {
              "topRatio": 0.55,
              "quoteWidth": 380,
              "showGreeks": false,
              "underlying": "CFFEX.IO2612",
              "selectedLegs": [
                { "instrumentId": "CFFEX.IO2612-C-3900", "isLong": true, "quantity": 1 }
              ]
            }
            """);

        var loaded = new OptionsPageStateStore(path).Load();

        Assert.Equal(0.55, loaded.TopRatio, 3);
        Assert.Equal(0, loaded.QuoteWidth, 3);
        Assert.Equal(3, loaded.SchemaVersion);
        Assert.Contains("vega", loaded.HiddenOptionColumns);
        Assert.Contains("delta", loaded.HiddenOptionColumns);
        Assert.Single(loaded.SelectedLegs);
    }
}
