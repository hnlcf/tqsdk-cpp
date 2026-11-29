using TqSdk.Indicator.Contracts;
using CSharpStrategy = TqSdk.Sample.CSharpStrategy.SmaCrossTemplateStrategy;
using FSharpStrategy = TqSdk.Sample.FSharpStrategy.SmaCrossTemplateStrategy;
using TqSdk.Strategy.Contracts;
using TqSdk.StrategyHost.Client;
using TqSdk.Host.Contracts;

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
        Assert.NotNull(crossed.Plots);
        Assert.Contains(crossed.Plots!, sample => sample.PlotId == "fast");
        Assert.Contains(crossed.Plots!, sample => sample.PlotId == "slow");
        Assert.Equal(2, descriptor.Plots.Count);

        await host.Client.StopAsync(descriptor.Id, timeout.Token);
        Assert.NotNull(host.Client);
    }

    [Theory]
    [InlineData(
        typeof(CSharpStrategy),
        "user.csharp-sma-cross",
        "TqSdk.Sample.CSharpStrategy.dll")]
    [InlineData(
        typeof(FSharpStrategy),
        "user.fsharp-sma-cross",
        "TqSdk.Sample.FSharpStrategy.dll")]
    public async Task UserStrategyDllIsLoadedAndProducesIntent(
        Type pluginType,
        string strategyId,
        string fileName)
    {
        var root = Path.Combine(
            Path.GetTempPath(), $"tqsdk-strategy-user-{Guid.NewGuid():N}");
        var userDirectory = Path.Combine(root, "strategies");
        Directory.CreateDirectory(userDirectory);
        File.Copy(
            pluginType.Assembly.Location,
            Path.Combine(userDirectory, fileName),
            overwrite: true);
        var endpoint = OperatingSystem.IsWindows()
            ? new TipEndpoint(
                TipTransportKind.NamedPipe,
                $"tqsdk-strategy-test.{Guid.NewGuid():N}")
            : new TipEndpoint(
                TipTransportKind.UnixDomainSocket,
                Path.Combine(root, $"tip-{Guid.NewGuid():N}.sock"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await StrategyHostProcess.StartAsync(
            new StrategyHostProcessOptions
            {
                Endpoint = endpoint,
                UserStrategyDirectory = userDirectory,
            },
            timeout.Token);
        var descriptors = await host.Client!.ListAsync(timeout.Token);
        Assert.True(
            descriptors.Any(strategy => strategy.Id == strategyId),
            "strategies: " + string.Join(",", descriptors.Select(item => item.Id))
            + " | host logs: " + string.Join(" | ", host.Logs));
        var descriptor = Assert.Single(
            descriptors, strategy => strategy.Id == strategyId);
        await host.Client.StartAsync(
            descriptor,
            new Dictionary<string, double>
            {
                ["fast"] = 2,
                ["slow"] = 3,
            },
            timeout.Token);
        foreach (var close in new[] { 10.0, 9.0, 8.0 })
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
        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
    }

    private static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        const int attempts = 20;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception exception) when (
                (exception is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt));
            }
        }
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
