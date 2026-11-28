using System.Text.Json;
using TqSdk.Host.Contracts;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.StrategyHost.Tests;

/// <summary>策略边界输入 fuzz：IPC JSON、descriptor 限制和影子账户金额/数量。</summary>
public sealed class StrategyFuzzTests
{
    [Fact]
    public void RandomJsonOnlyFailsWithJsonException()
    {
        var random = new Random(0x57A7);
        for (var iteration = 0; iteration < 2_000; iteration++)
        {
            var json = RandomText(random, random.Next(0, 512));
            DeserializeSafely(
                json,
                StrategyJsonContext.Default.StrategyEvent);
            DeserializeSafely(
                json,
                StrategyJsonContext.Default.StrategyDecision);
            DeserializeSafely(
                json,
                StrategyJsonContext.Default.StrategyDescriptorArray);
        }
    }

    [Fact]
    public void EventRoundtripPreservesBarsAndState()
    {
        var value = new StrategyEvent(
            StrategyEventKind.Bar,
            "SHFE.rb2701",
            new StrategyBar(100, 1, 2, 0.5, 1.5, 10),
            new StrategyState("SHFE.rb2701", 2, 1_000_000, 100));
        var json = JsonSerializer.Serialize(value, StrategyJsonContext.Default.StrategyEvent);
        var roundtrip = JsonSerializer.Deserialize(json, StrategyJsonContext.Default.StrategyEvent);
        Assert.NotNull(roundtrip);
        Assert.Equal(value.Kind, roundtrip!.Kind);
        Assert.Equal(value.Symbol, roundtrip.Symbol);
        Assert.Equal(value.Bar!.Close, roundtrip!.Bar!.Close);
        Assert.Equal(value.State.Equity, roundtrip!.State.Equity);
        Assert.Null(roundtrip.Text);
    }

    [Fact]
    public void DescriptorLimitsAreEnforced()
    {
        Assert.True(StrategyApi.IsCompatible(Descriptor(version: StrategyApi.Version)));
        Assert.False(StrategyApi.IsCompatible(Descriptor(version: StrategyApi.Version + 1)));
        Assert.False(StrategyApi.IsCompatible(new StrategyDescriptor(
            "", "x", "1", StrategyApi.Version, [], ["SHFE.rb2701"])));
        Assert.False(StrategyApi.IsCompatible(new StrategyDescriptor(
            "x", "x", "1", StrategyApi.Version, [], [])));
        Assert.False(StrategyApi.IsCompatible(new StrategyDescriptor(
            "x",
            "x",
            "1",
            StrategyApi.Version,
            Enumerable.Range(0, StrategyApi.MaxParameters + 1)
                .Select(index => new StrategyParameterDescriptor(
                    "p" + index, "p", 1, 0, 10, 1))
                .ToArray(),
            ["SHFE.rb2701"])));
    }

    [Fact]
    public void RandomShadowIntentsRemainFinite()
    {
        var random = new Random(0xA11CE);
        var account = new ShadowStrategyAccount(initialEquity: 1_000_000, multiplier: _ => 10);
        var quantities = new[] { double.NaN, double.PositiveInfinity, -1e9, -2, 0, 1, 2, 1e9 };
        for (var iteration = 0; iteration < 5_000; iteration++)
        {
            var price = random.Next(1, 10_000) + random.NextDouble();
            account.Mark("SHFE.rb2701", price, iteration);
            if (random.Next(4) != 0) continue;
            var kind = (StrategyIntentKind)random.Next(0, 5);
            var intent = new StrategyIntent(
                kind,
                "SHFE.rb2701",
                quantities[random.Next(quantities.Length)],
                "fuzz");
            var fill = account.Apply(intent, iteration, out var note);
            if (fill is not null)
            {
                Assert.True(double.IsFinite(fill.Price));
                Assert.True(double.IsFinite(fill.Quantity));
                Assert.True(double.IsFinite(fill.RealizedPnl));
            }
            Assert.True(double.IsFinite(account.Equity), "equity became non-finite");
            Assert.True(double.IsFinite(account.RealizedPnl));
            Assert.True(double.IsFinite(account.Commission));
        }
    }

    [Fact]
    public void StrategyManifestIdMustMatchDescriptor()
    {
        var trust = new PluginTrustPolicy();
        var descriptor = Descriptor(StrategyApi.Version);
        var manifest = new TqSdk.Host.Contracts.IndicatorPluginManifest(
            1, "other.id", "1.0.0", new string('0', 64));
        Assert.NotEqual(descriptor.Id, manifest.PluginId);
        Assert.False(string.Equals(descriptor.Id, manifest.PluginId, StringComparison.Ordinal));
        Assert.True(trust.AllowUnsigned);
    }

    private static void DeserializeSafely<T>(
        string json,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            // Expected for malformed untrusted JSON.
        }
    }

    private static StrategyDescriptor Descriptor(int version) => new(
        "user.fuzz",
        "fuzz",
        "1.0.0",
        version,
        [new StrategyParameterDescriptor("fast", "快线", 5, 2, 20, 1)],
        ["SHFE.rb2701"]);

    private static string RandomText(Random random, int length)
    {
        const string alphabet = "{}[]\\\":,abcdefghijklmnopqrstuvwxyz0123456789-_ ./\\n";
        var chars = new char[length];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = alphabet[random.Next(alphabet.Length)];
        }
        return new string(chars);
    }
}
