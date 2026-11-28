using System.Security.Cryptography;
using System.Text.Json;
using TqSdk.Indicator.Compiler;
using TqSdk.Indicator.Contracts;
using TqSdk.IndicatorHost.Client;
using TqSdk.Sample.CSharpIndicator;
using TqSdk.Host.Contracts;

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
        Assert.True(File.Exists(
            IndicatorPluginManifest.PathForDll(Path.Combine(installDirectory, "test.fcs.dll"))));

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

        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
    }

    [Fact]
    public async Task CompilesMultipleSourceFilesInOrder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-multi-{Guid.NewGuid():N}");
        var helperPath = Path.Combine(root, "helper.fs");
        var mainPath = Path.Combine(root, "main.fs");
        var cacheDirectory = Path.Combine(root, "cache");
        var installDirectory = Path.Combine(root, "plugins");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            helperPath,
            """
            namespace MultiTest
            module Helper =
                let offset = 7.0
            """);
        await File.WriteAllTextAsync(
            mainPath,
            """
            namespace MultiTest
            open TqSdk.Indicator.Contracts
            type MultiPlugin() =
                let descriptor =
                    IndicatorDescriptor(
                        "test.multi", "多文件测试", "1.0.0", IndicatorApi.Version,
                        [||],
                        [| IndicatorOutputDescriptor("value", "值", "main", IndicatorPlotKind.Line) |])
                interface IIndicatorPlugin with
                    member _.Descriptor = descriptor
                    member _.Compute(bars, parameters, cancellationToken) =
                        cancellationToken.ThrowIfCancellationRequested()
                        [| Array.init bars.Count (fun index -> bars.[index].Close + Helper.offset) |]
            """);
        var compiler = new IndicatorCompilerService();
        var compiled = await compiler.CompileCachedAsync(
            [helperPath, mainPath],
            "test.multi",
            cacheDirectory,
            installDirectory);
        Assert.True(compiled.Success, compiled.Error);
        var installDll = Path.Combine(installDirectory, "test.multi.dll");
        Assert.True(File.Exists(installDll));
        Assert.True(File.Exists(IndicatorPluginManifest.PathForDll(installDll)));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = TestEndpoint(root),
                UserPluginDirectory = installDirectory,
            },
            timeout.Token);
        var plugins = await host.Client!.ListAsync(timeout.Token);
        var descriptor = Assert.Single(plugins, plugin => plugin.Id == "test.multi");
        var bars = BuildBars(20);
        var outputs = await host.Client.ComputeAsync(
            descriptor, bars, new Dictionary<string, double>(), 1, timeout.Token);
        Assert.Equal(bars[0].Close + 7.0, outputs[0][0], 6);
        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
    }

    [Fact]
    public async Task ManifestUsesDeclaredPluginIdInsteadOfSourceFileName()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-id-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(root, "source", "MultiEma.fs");
        var cacheDirectory = Path.Combine(root, "cache");
        var installDirectory = Path.Combine(root, "plugins");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            SampleSource.Replace("test.fcs", "user.multi-ema", StringComparison.Ordinal));
        var compiler = new IndicatorCompilerService();

        var first = await compiler.CompileCachedAsync(
            sourcePath, "MultiEma", cacheDirectory, installDirectory);
        Assert.True(first.Success, first.Error);
        Assert.Equal("user.multi-ema", first.PluginId);
        var installedDll = Path.Combine(installDirectory, "user.multi-ema.dll");
        Assert.Equal(installedDll, first.DllPath);
        var manifestOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        var manifest = JsonSerializer.Deserialize<IndicatorPluginManifest>(
            await File.ReadAllTextAsync(IndicatorPluginManifest.PathForDll(installedDll)),
            manifestOptions);
        Assert.NotNull(manifest);
        Assert.Equal("user.multi-ema", manifest.PluginId);

        // 旧版本按文件名安装：DLL 内容相同，但清单 id 写成了 MultiEma。
        var legacyDll = Path.Combine(installDirectory, "MultiEma.dll");
        File.Copy(installedDll, legacyDll);
        await File.WriteAllTextAsync(
            IndicatorPluginManifest.PathForDll(legacyDll),
            JsonSerializer.Serialize(
                new IndicatorPluginManifest(
                    IndicatorPluginManifest.CurrentSchemaVersion,
                    "MultiEma",
                    "1.0.0",
                    IndicatorPluginManifest.Sha256Hex(legacyDll),
                    null),
                manifestOptions));

        // 重新导入同一份源码：命中缓存也要按 Descriptor.Id 安装并清理残留。
        var second = await compiler.CompileCachedAsync(
            sourcePath, "MultiEma", cacheDirectory, installDirectory);
        Assert.True(second.Success, second.Error);
        Assert.True(second.Cached);
        Assert.Equal("user.multi-ema", second.PluginId);
        Assert.False(File.Exists(legacyDll));
        Assert.False(File.Exists(IndicatorPluginManifest.PathForDll(legacyDll)));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = TestEndpoint(root),
                UserPluginDirectory = installDirectory,
            },
            timeout.Token);
        var plugins = await host.Client!.ListAsync(timeout.Token);
        Assert.Contains(plugins, plugin => plugin.Id == "user.multi-ema");
        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
    }

    [Fact]
    public async Task PrecompiledCSharpIndicatorLoadsFromPluginDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-csharp-{Guid.NewGuid():N}");
        var installDirectory = Path.Combine(root, "plugins");
        var compiler = new IndicatorCompilerService();
        var installed = compiler.InstallDll(
            typeof(CSharpEmaPlugin).Assembly.Location,
            installDirectory);
        Assert.True(installed.Success, installed.Error);
        Assert.Equal("user.csharp-ema", installed.PluginId);
        var dllPath = Path.Combine(installDirectory, "user.csharp-ema.dll");
        Assert.Equal(dllPath, installed.DllPath);
        var manifest = JsonSerializer.Deserialize<IndicatorPluginManifest>(
            await File.ReadAllTextAsync(IndicatorPluginManifest.PathForDll(dllPath)),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.NotNull(manifest);
        Assert.Equal("user.csharp-ema", manifest.PluginId);
        Assert.Equal("1.0.0", manifest.Version);
        Assert.Equal(IndicatorPluginManifest.Sha256Hex(dllPath), manifest.DllSha256);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = TestEndpoint(root),
                UserPluginDirectory = installDirectory,
            },
            timeout.Token);
        var plugins = await host.Client!.ListAsync(timeout.Token);
        var descriptor = Assert.Single(plugins, plugin => plugin.Id == "user.csharp-ema");
        var outputs = await host.Client.ComputeAsync(
            descriptor,
            BuildBars(300),
            new Dictionary<string, double> { ["period1"] = 5, ["period2"] = 20 },
            barVersion: 1,
            timeout.Token);
        Assert.Equal(2, outputs.Length);
        Assert.All(outputs, output => Assert.Equal(300, output.Length));
        Assert.True(double.IsNaN(outputs[0][3]));
        Assert.True(double.IsFinite(outputs[1][^1]));
        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
    }

    [Fact]
    public async Task CompilerProcessInstallsPrecompiledDll()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-dll-install-{Guid.NewGuid():N}");
        var result = await IndicatorCompilerProcess.InstallDllAsync(
            typeof(CSharpEmaPlugin).Assembly.Location,
            new IndicatorCompilerOptions
            {
                PluginDirectory = Path.Combine(root, "plugins"),
            });
        Assert.True(result.Success, result.Error);
        Assert.Equal("user.csharp-ema", result.PluginId);
        Assert.NotNull(result.DllPath);
        Assert.True(File.Exists(result.DllPath));
        Assert.True(File.Exists(IndicatorPluginManifest.PathForDll(result.DllPath)));
        await DeleteDirectoryWithRetryAsync(root);
    }

    [Fact]
    public async Task TrustPolicyRejectsUnsignedAndAllowsHashAllowlist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-trust-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(root, "source", "trust.fs");
        var cacheDirectory = Path.Combine(root, "cache");
        var installDirectory = Path.Combine(root, "plugins");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            SampleSource.Replace("test.fcs", "test.trust", StringComparison.Ordinal));
        var compiler = new IndicatorCompilerService();
        var compiled = await compiler.CompileCachedAsync(
            sourcePath,
            "test.trust",
            cacheDirectory,
            installDirectory);
        Assert.True(compiled.Success, compiled.Error);
        var dllPath = Path.Combine(installDirectory, "test.trust.dll");
        var hash = IndicatorPluginManifest.Sha256Hex(dllPath);
        var trustPath = Path.Combine(root, "trust.json");

        await File.WriteAllTextAsync(
            trustPath,
            """
            {
              "schemaVersion": 1,
              "allowUnsigned": false,
              "requireManifest": true,
              "requireSignature": true
            }
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using (var host = await IndicatorHostProcess.StartAsync(
                         new IndicatorHostProcessOptions
                         {
                             Endpoint = TestEndpoint(root),
                             UserPluginDirectory = installDirectory,
                             TrustPath = trustPath,
                         },
                         timeout.Token))
        {
            var plugins = await host.Client!.ListAsync(timeout.Token);
            Assert.DoesNotContain(plugins, plugin => plugin.Id == "test.trust");
        }

        await File.WriteAllTextAsync(
            trustPath,
            $$"""
            {
              "schemaVersion": 1,
              "allowUnsigned": false,
              "requireManifest": true,
              "requireSignature": true,
              "trustedPlugins": [
                { "pluginId": "test.trust", "dllSha256": "{{hash}}" }
              ]
            }
            """);
        await using (var host = await IndicatorHostProcess.StartAsync(
                         new IndicatorHostProcessOptions
                         {
                             Endpoint = TestEndpoint(root),
                             UserPluginDirectory = installDirectory,
                             TrustPath = trustPath,
                         },
                         timeout.Token))
        {
            var plugins = await host.Client!.ListAsync(timeout.Token);
            Assert.Contains(plugins, plugin => plugin.Id == "test.trust");
        }

        await DeleteDirectoryWithRetryAsync(root);
    }

    [Fact]
    public async Task SignedManifestLoadsWithTrustedPublicKey()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tqsdk-sign-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(root, "source", "signed.fs");
        var cacheDirectory = Path.Combine(root, "cache");
        var installDirectory = Path.Combine(root, "plugins");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            SampleSource.Replace("test.fcs", "test.signed", StringComparison.Ordinal));
        var compiler = new IndicatorCompilerService();
        var compiled = await compiler.CompileCachedAsync(
            sourcePath,
            "test.signed",
            cacheDirectory,
            installDirectory);
        Assert.True(compiled.Success, compiled.Error);
        var dllPath = Path.Combine(installDirectory, "test.signed.dll");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPath = Path.Combine(root, "private.pem");
        await File.WriteAllTextAsync(privateKeyPath, key.ExportPkcs8PrivateKeyPem());
        IndicatorCompilerService.SignManifest(dllPath, privateKeyPath, "test-key");
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        var trustPath = Path.Combine(root, "trust.json");
        await File.WriteAllTextAsync(
            trustPath,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                allowUnsigned = false,
                requireManifest = true,
                requireSignature = true,
                trustedKeys = new[]
                {
                    new { keyId = "test-key", publicKeyPem = publicKey },
                },
            }));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await IndicatorHostProcess.StartAsync(
            new IndicatorHostProcessOptions
            {
                Endpoint = TestEndpoint(root),
                UserPluginDirectory = installDirectory,
                TrustPath = trustPath,
            },
            timeout.Token);
        var plugins = await host.Client!.ListAsync(timeout.Token);
        Assert.Contains(plugins, plugin => plugin.Id == "test.signed");
        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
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
        await host.DisposeAsync();
        await DeleteDirectoryWithRetryAsync(root);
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
        Assert.Equal("test.process", result.PluginId);
        Assert.True(File.Exists(result.DllPath));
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
            catch (Exception ex) when (
                (ex is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                // Windows may still hold the loaded plugin DLL for a short
                // time after the host process exits. Drop test references,
                // force a collection, then retry with linear backoff.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt));
            }
        }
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
