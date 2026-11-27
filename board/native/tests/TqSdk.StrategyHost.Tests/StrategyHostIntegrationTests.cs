using TqSdk.Indicator.Contracts;
using TqSdk.Strategy.Contracts;
using TqSdk.StrategyHost.Client;

namespace TqSdk.StrategyHost.Tests;

public sealed class StrategyHostIntegrationTests
{
    [Fact]
    public async Task HostReturnsTargetPositionIntentWithoutTrading()
    {
        var endpoint = OperatingSystem.IsWindows()
            ? new TipEndpoint(
                TipTransportKind.NamedPipe,
                $"tqsdk-strategy-test.{Guid.NewGuid():N}")
            : new TipEndpoint(
                TipTransportKind.UnixDomainSocket,
                Path.Combine(
                    Path.GetTempPath(),
                    $"tqsdk-strategy-{Guid.NewGuid():N}.sock"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await StrategyHostProcess.StartAsync(
            new StrategyHostProcessOptions
            {
                Endpoint = endpoint,
                UserStrategyDirectory = Path.Combine(
                    Path.GetTempPath(),
                    $"tqsdk-strategies-{Guid.NewGuid():N}"),
            },
            timeout.Token);
        var descriptors = await host.Client!.ListAsync(timeout.Token);
        var descriptor = Assert.Single(
            descriptors, strategy => strategy.Id == "builtin.sma-cross");
        await host.Client.StartAsync(
            descriptor,
            new Dictionary<string, double>
            {
                ["fast"] = 2,
                ["slow"] = 3,
            },
            timeout.Token);

        var closes = new[] { 10.0, 9.0, 8.0 };
        foreach (var close in closes)
        {
            var decision = await host.Client.SendEventAsync(
                descriptor.Id,
                Bar(close, 0),
                timeout.Token);
            Assert.Empty(decision.Intents);
        }
        var crossed = await host.Client.SendEventAsync(
            descriptor.Id,
            Bar(11, 0),
            timeout.Token);
        var intent = Assert.Single(crossed.Intents);
        Assert.Equal(StrategyIntentKind.TargetPosition, intent.Kind);
        Assert.Equal(1, intent.Quantity);
        Assert.Equal("SHFE.rb2701", intent.Symbol);

        await host.Client.StopAsync(descriptor.Id, timeout.Token);
        Assert.NotNull(host.Client);
    }

    private static StrategyEvent Bar(double close, double position) =>
        new(
            StrategyEventKind.Bar,
            "SHFE.rb2701",
            new StrategyBar(
                1_700_000_000_000,
                close,
                close + 1,
                close - 1,
                close,
                100),
            new StrategyState(
                "SHFE.rb2701", position, 1_000_000, 1_700_000_000_000));
}
