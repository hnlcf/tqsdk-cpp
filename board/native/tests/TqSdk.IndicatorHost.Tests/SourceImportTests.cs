using TqSdk.Indicator.Compiler;
using TqSdk.Indicator.Contracts;
using TqSdk.IndicatorHost.Client;

namespace TqSdk.IndicatorHost.Tests;

public sealed class SourceImportTests
{
    [Fact]
    public async Task FcsCompilesCachesAndHostLoadsSourcePlugin()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-fcs-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(root, "source", "test_plugin.fs");
        var cacheDirectory = Path.Combine(root, "cache");
        var installDirectory = Path.Combine(root, "plugins");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, SampleSource);
        var compiler = new IndicatorCompilerService();

        var first = await compiler.CompileCachedAsync(
            sourcePath,
            "test.fcs",
            cacheDirectory,
            installDirectory);
        Assert.True(first.Success, first.Error);
        Assert.False(first.Cached);
        Assert.True(File.Exists(Path.Combine(installDirectory, "test.fcs.dll")));

        var second = await compiler.CompileCachedAsync(
            sourcePath,
            "test.fcs",
            cacheDirectory,
            installDirectory);
        Assert.True(second.Success, second.Error);
        Assert.True(second.Cached);

        var endpoint = TestEndpoint(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = endpoint,
                UserPluginDirectory = installDirectory,
            },
            timeout.Token);
        var plugins = await host.Client!.ListAsync(timeout.Token);
        var descriptor = Assert.Single(plugins, plugin => plugin.Id == "test.fcs");
        var outputs = await host.Client.ComputeAsync(
            descriptor,
            BuildBars(100),
            new Dictionary<string, double> { ["period"] = 20 },
            barVersion: 1,
            timeout.Token);
        Assert.Single(outputs);
        Assert.Equal(100, outputs[0].Length);
        Assert.True(double.IsFinite(outputs[0][^1]));
        Assert.Equal(BuildBars(100)[0].Close + 20, outputs[0][0], 6);

        await host.Client.UninstallAsync("test.fcs", timeout.Token);
        Assert.False(File.Exists(Path.Combine(installDirectory, "test.fcs.dll")));
        var remaining = await host.Client.ListAsync(timeout.Token);
        Assert.DoesNotContain(remaining, plugin => plugin.Id == "test.fcs");
        await Assert.ThrowsAsync<IndicatorHostException>(
            () => host.Client.UninstallAsync("builtin.ema", timeout.Token));

        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("MultiEma.fs", "user.multi-ema", 6)]
    [InlineData("IndicatorTemplate.fs", "user.template", 2)]
    public async Task SampleTemplatesCompileAndLoad(
        string fileName,
        string pluginId,
        int expectedOutputs)
    {
        var sourcePath = Path.Combine(AppContext.BaseDirectory, "samples", fileName);
        Assert.True(File.Exists(sourcePath), sourcePath);
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-sample-{Guid.NewGuid():N}");
        var cacheDirectory = Path.Combine(root, "cache");
        var installDirectory = Path.Combine(root, "plugins");
        var compiler = new IndicatorCompilerService();
        var compiled = await compiler.CompileCachedAsync(
            sourcePath,
            pluginId,
            cacheDirectory,
            installDirectory);
        Assert.True(compiled.Success, compiled.Error);

        var endpoint = TestEndpoint(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = endpoint,
                UserPluginDirectory = installDirectory,
            },
            timeout.Token);
        var plugins = await host.Client!.ListAsync(timeout.Token);
        var descriptor = Assert.Single(plugins, plugin => plugin.Id == pluginId);
        var parameters = descriptor.Parameters.ToDictionary(
            parameter => parameter.Id,
            parameter => parameter.Default);
        var outputs = await host.Client.ComputeAsync(
            descriptor,
            BuildBars(300),
            parameters,
            barVersion: 1,
            timeout.Token);
        Assert.Equal(expectedOutputs, outputs.Length);
        Assert.All(outputs, output =>
        {
            Assert.Equal(300, output.Length);
            Assert.True(double.IsFinite(output[^1]));
        });
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task CompilerProcessCompilesAndInstallsPlugin()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-fcs-process-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(root, "source", "process_plugin.fs");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, SampleSource.Replace("test.fcs", "test.process"));
        var result = await IndicatorCompilerProcess.CompileAndInstallAsync(
            sourcePath,
            "test.process",
            new IndicatorCompilerOptions
            {
                PluginDirectory = Path.Combine(root, "plugins"),
                CacheDirectory = Path.Combine(root, "cache"),
            });
        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(result.DllPath));
        Directory.Delete(root, recursive: true);
    }

    private static TipEndpoint TestEndpoint(string root) =>
        OperatingSystem.IsWindows()
            ? new TipEndpoint(
                TipTransportKind.NamedPipe,
                $"tqsdk-test-{Guid.NewGuid():N}")
            : new TipEndpoint(
                TipTransportKind.UnixDomainSocket,
                Path.Combine(root, $"tip-{Guid.NewGuid():N}.sock"));

    private static IndicatorBar[] BuildBars(int count)
    {
        const long start = 1_700_000_000_000;
        return Enumerable.Range(0, count)
            .Select(index =>
            {
                var close = 100 + index * 0.5;
                return new IndicatorBar(
                    start + index * 60_000L,
                    close - 0.2,
                    close + 0.5,
                    close - 0.5,
                    close,
                    100 + index);
            })
            .ToArray();
    }

    private const string SampleSource = """
        namespace TestPlugin

        open TqSdk.Indicator.Contracts

        type TestPlugin() =
            let descriptor =
                IndicatorDescriptor(
                    "test.fcs",
                    "FCS 测试插件",
                    "1.0.0",
                    IndicatorApi.Version,
                    [| IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 20, 1, 100, 1) |],
                    [| IndicatorOutputDescriptor("value", "值", "main", IndicatorPlotKind.Line) |])

            interface IIndicatorPlugin with
                member _.Descriptor = descriptor
                member _.Compute(bars, parameters, cancellationToken) =
                    cancellationToken.ThrowIfCancellationRequested()
                    [| Array.init bars.Count (fun index -> bars.[index].Close + parameters.["period"] + float index) |]
        """;
}
