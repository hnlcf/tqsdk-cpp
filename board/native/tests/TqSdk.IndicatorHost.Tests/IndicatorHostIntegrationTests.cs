using TqSdk.Indicator.Contracts;
using TqSdk.IndicatorHost.Client;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost.Tests;

public sealed class IndicatorHostIntegrationTests
{
    [Fact]
    public async Task HostListsAndComputesEmaOverUnixSocket()
    {
        // Windows CI uses the named-pipe path below; AF_UNIX support varies by runner.
        if (OperatingSystem.IsWindows()) return;
        var endpoint = new TipEndpoint(
            TipTransportKind.UnixDomainSocket,
            Path.Combine(Path.GetTempPath(), $"tq-tip-{Guid.NewGuid():N}.sock"));
        await AssertHostAsync(endpoint);
    }

    [Fact]
    public async Task HostListsAndComputesEmaOverNamedPipe()
    {
        var endpoint = new TipEndpoint(
            TipTransportKind.NamedPipe,
            $"tqsdk-test.{Guid.NewGuid():N}");
        await AssertHostAsync(endpoint);
    }

    [Fact]
    public void BuiltInEmaPluginComputes()
    {
        IIndicatorPlugin plugin = new TqSdk.Indicators.BuiltIn.EmaPlugin();
        var descriptor = plugin.Descriptor;
        Assert.Equal("builtin.ema", descriptor.Id);
        Assert.Equal(2, descriptor.Parameters.Length);
        Assert.Equal(2, descriptor.Outputs.Length);

        var bars = BuildBars(200);
        var values = descriptor.Parameters.ToDictionary(
            parameter => parameter.Id,
            parameter => parameter.Default);
        var outputs = plugin.Compute(bars, values, CancellationToken.None);

        Assert.Equal(2, outputs.Length);
        Assert.All(outputs, output => Assert.Equal(bars.Length, output.Length));
        Assert.True(double.IsFinite(outputs[0][^1]));
        Assert.True(double.IsFinite(outputs[1][^1]));
    }

    private static async Task AssertHostAsync(TipEndpoint endpoint)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var userPluginDirectory = Path.Combine(
            Path.GetTempPath(),
            $"tqsdk-test-plugins-{Guid.NewGuid():N}");
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = endpoint,
                UserPluginDirectory = userPluginDirectory,
            },
            timeout.Token);
        Assert.NotNull(host.Client);

        var plugins = await host.Client.ListAsync(timeout.Token);
        var ema = Assert.Single(plugins, plugin => plugin.Id == "builtin.ema");
        Assert.Contains(plugins, plugin => plugin.Id == "builtin.boll");
        Assert.Contains(plugins, plugin => plugin.Id == "builtin.rsi");
        Assert.Contains(plugins, plugin => plugin.Id == "builtin.macd");
        Assert.Contains(plugins, plugin => plugin.Id == "builtin.atr");

        var bars = BuildBars(200);
        var parameters = ema.Parameters.ToDictionary(
            parameter => parameter.Id,
            parameter => parameter.Default);
        var outputs = await host.Client.ComputeAsync(
            ema,
            bars,
            parameters,
            barVersion: 1,
            timeout.Token);

        Assert.Equal(2, outputs.Length);
        Assert.All(outputs, output => Assert.Equal(bars.Length, output.Length));
        Assert.True(double.IsFinite(outputs[0][^1]));
        Assert.True(double.IsFinite(outputs[1][^1]));

        foreach (var descriptor in plugins)
        {
            var values = descriptor.Parameters.ToDictionary(
                parameter => parameter.Id,
                parameter => parameter.Default);
            var all = await host.Client.ComputeAsync(
                descriptor,
                bars,
                values,
                barVersion: 2,
                timeout.Token);
            Assert.Equal(descriptor.Outputs.Length, all.Length);
            Assert.All(all, output => Assert.Equal(bars.Length, output.Length));
            Assert.True(double.IsFinite(all[0][^1]), descriptor.Id);
        }
    }

    private static IndicatorBar[] BuildBars(int count)
    {
        var bars = new IndicatorBar[count];
        const long start = 1_700_000_000_000;
        for (var index = 0; index < count; index++)
        {
            var close = 100 + index * 0.5;
            bars[index] = new IndicatorBar(
                start + index * 60_000L,
                close - 0.2,
                close + 0.5,
                close - 0.5,
                close,
                100 + index);
        }
        return bars;
    }
}
