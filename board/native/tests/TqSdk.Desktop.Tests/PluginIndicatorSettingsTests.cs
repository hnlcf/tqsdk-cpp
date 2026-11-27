using TqSdk.Indicator.Contracts;

namespace TqSdk.Desktop.Tests;

public sealed class PluginIndicatorSettingsTests
{
    [Fact]
    public void NormalizeUsesDescriptorBoundsAndDefaults()
    {
        var descriptor = Descriptor();
        var descriptorMap = new Dictionary<string, IndicatorDescriptor>
        {
            [descriptor.Id] = descriptor,
        };
        var settings = new PluginIndicatorSettings
        {
            Plugins =
            [
                new PluginIndicatorConfig
                {
                    Id = descriptor.Id,
                    Enabled = true,
                    Parameters = new Dictionary<string, double>
                    {
                        ["period"] = 999,
                        ["multiplier"] = -2,
                        ["flag"] = 0.8,
                        ["mode"] = 2.6,
                    },
                },
            ],
        };

        var normalized = settings.Normalized(descriptorMap);
        var plugin = Assert.Single(normalized.Plugins);
        Assert.True(plugin.Enabled);
        Assert.Equal(500, plugin.Parameters["period"]);
        Assert.Equal(0.1, plugin.Parameters["multiplier"], 3);
        Assert.Equal(1, plugin.Parameters["flag"]);
        Assert.Equal(3, plugin.Parameters["mode"]);
    }

    [Fact]
    public void NormalizeDeduplicatesAndFillsMissingDefaults()
    {
        var descriptor = Descriptor();
        var descriptorMap = new Dictionary<string, IndicatorDescriptor>
        {
            [descriptor.Id] = descriptor,
        };
        var settings = new PluginIndicatorSettings
        {
            Plugins =
            [
                new PluginIndicatorConfig { Id = descriptor.Id, Enabled = true },
                new PluginIndicatorConfig { Id = descriptor.Id, Enabled = false },
            ],
        };

        var normalized = settings.Normalized(descriptorMap);
        var plugin = Assert.Single(normalized.Plugins);
        Assert.Equal(20, plugin.Parameters["period"]);
        Assert.Equal(2.0, plugin.Parameters["multiplier"]);
        Assert.Equal(0, plugin.Parameters["flag"]);
        Assert.Equal(1, plugin.Parameters["mode"]);
    }

    [Fact]
    public void WithPluginPreservesOtherPlugins()
    {
        var first = Descriptor();
        var second = new IndicatorDescriptor(
            "user.second",
            "Second",
            "1.0.0",
            IndicatorApi.Version,
            [],
            [new IndicatorOutputDescriptor("value", "Value", "main", IndicatorPlotKind.Line)]);
        var settings = new PluginIndicatorSettings
        {
            Plugins =
            [
                new PluginIndicatorConfig { Id = first.Id, Enabled = true },
                new PluginIndicatorConfig { Id = second.Id, Enabled = false },
            ],
        };

        var updated = settings.WithPlugin(first, enabled: false, new Dictionary<string, double>
        {
            ["period"] = 50,
            ["multiplier"] = 3,
            ["flag"] = 1,
            ["mode"] = 2,
        });

        Assert.Equal(2, updated.Plugins.Count);
        Assert.False(updated.Find(first.Id)!.Enabled);
        Assert.Equal(50, updated.Find(first.Id)!.Parameters["period"]);
        Assert.False(updated.Find(second.Id)!.Enabled);
    }

    [Fact]
    public void OutputOverridesNormalizeAndPreserveOnlyKnownOutputs()
    {
        var descriptor = Descriptor();
        var descriptorMap = new Dictionary<string, IndicatorDescriptor>
        {
            [descriptor.Id] = descriptor,
        };
        var settings = new PluginIndicatorSettings
        {
            Plugins =
            [
                new PluginIndicatorConfig
                {
                    Id = descriptor.Id,
                    Enabled = true,
                    Outputs = new Dictionary<string, PluginOutputConfig>
                    {
                        ["value"] = new PluginOutputConfig
                        {
                            Visible = false,
                            Pane = "  custom  ",
                            Color = "#00ff00",
                            LineStyle = Chart.Core.ChartLineStyle.Dashed,
                            LineWidth = 2.5,
                        },
                        ["unknown"] = new PluginOutputConfig(),
                    },
                },
            ],
        };

        var normalized = settings.Normalized(descriptorMap);
        var output = Assert.Single(normalized.Plugins).Outputs;
        var value = Assert.Single(output).Value;
        Assert.False(value.Visible);
        Assert.Equal("custom", value.Pane);
        Assert.Equal("#00FF00", value.Color);
        Assert.Equal(Chart.Core.ChartLineStyle.Dashed, value.LineStyle);
        Assert.Equal(2.5, value.LineWidth, 3);
    }

    [Fact]
    public void StoreRoundTripsAndCorruptFileFallsBack()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"tqsdk-plugin-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "plugin-indicators.json");
        var store = new PluginIndicatorSettingsStore(path);
        var descriptor = Descriptor();
        var settings = new PluginIndicatorSettings()
            .WithPlugin(descriptor, enabled: true, new Dictionary<string, double>
            {
                ["period"] = 30,
            });

        store.Save(settings);
        var loaded = store.Load();
        Assert.True(loaded.Find(descriptor.Id)!.Enabled);
        Assert.Equal(30, loaded.Find(descriptor.Id)!.Parameters["period"]);

        File.WriteAllText(path, "{ broken");
        Assert.Empty(store.Load().Plugins);
        Directory.Delete(directory, recursive: true);
    }

    private static IndicatorDescriptor Descriptor() =>
        new(
            "user.test",
            "Test",
            "1.0.0",
            IndicatorApi.Version,
            [
                new IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 20, 1, 500),
                new IndicatorParameterDescriptor("multiplier", "倍数", IndicatorParameterKind.Float, 2, 0.1, 10),
                new IndicatorParameterDescriptor("flag", "开关", IndicatorParameterKind.Bool, 0, 0, 1),
                new IndicatorParameterDescriptor("mode", "模式", IndicatorParameterKind.Enum, 1, 1, 3),
            ],
            [new IndicatorOutputDescriptor("value", "Value", "main", IndicatorPlotKind.Line)]);
}
