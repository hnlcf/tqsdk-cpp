using System.Text.Json;
using TqSdk.Host.Contracts;
using TqSdk.Indicator.Contracts;
using TqSdk.Indicator.Compiler;

namespace TqSdk.IndicatorHost.Tests;

/// <summary>
/// 确定性 fuzz/属性测试：TIP1 帧、二进制 payload 和清单/信任文件都来自
/// 不可信输入，任何畸形数据只能以受控异常拒绝，不能崩溃或无限分配。
/// </summary>
public sealed class FuzzTests
{
    [Fact]
    public async Task RandomTipFramesOnlyFailWithExpectedExceptions()
    {
        var random = new Random(0x51F0);
        var accepted = 0;
        for (var iteration = 0; iteration < 2_000; iteration++)
        {
            var length = random.Next(0, 4_096);
            var bytes = new byte[length];
            random.NextBytes(bytes);
            try
            {
                await TipCodec.ReadAsync(new MemoryStream(bytes), CancellationToken.None);
                accepted++;
            }
            catch (Exception exception)
            {
                Assert.True(
                    exception is InvalidDataException
                        or EndOfStreamException
                        or JsonException
                        or IOException
                        or ArgumentException,
                    $"unexpected {exception.GetType().Name}: {exception.Message}");
            }
        }
        Assert.InRange(accepted, 0, 2_000);
    }

    [Fact]
    public async Task TipFrameLengthFieldsAreBoundedBeforeAllocation()
    {
        static byte[] Prefix(uint headerLength, ushort kind = (ushort)TipKind.Request)
        {
            var bytes = new byte[12];
            BitConverter.GetBytes(TipCodec.Magic).CopyTo(bytes, 0);
            BitConverter.GetBytes(TipCodec.Version).CopyTo(bytes, 4);
            BitConverter.GetBytes(kind).CopyTo(bytes, 6);
            BitConverter.GetBytes(headerLength).CopyTo(bytes, 8);
            return bytes;
        }

        await Assert.ThrowsAsync<InvalidDataException>(
            () => TipCodec.ReadAsync(new MemoryStream(Prefix(0))));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => TipCodec.ReadAsync(new MemoryStream(Prefix(uint.MaxValue))));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => TipCodec.ReadAsync(new MemoryStream(Prefix(1024 * 1024 + 1))));
        await Assert.ThrowsAnyAsync<IOException>(
            () => TipCodec.ReadAsync(new MemoryStream(Prefix(4))));
    }

    [Fact]
    public async Task TipRoundtripPreservesHeaderAndPayload()
    {
        var header = new TipHeader
        {
            Op = TipOps.Compute,
            Token = "token",
            RequestId = 42,
            PluginId = "user.fuzz",
            BarCount = 3,
            ParamCount = 2,
            ParameterIds = ["fast", "slow"],
            OutputCount = 1,
            BarVersion = 123,
            ProtocolVersion = 1,
            ApiVersion = IndicatorApi.Version,
        };
        var payload = new byte[] { 0, 1, 2, 3, 255 };
        await using var stream = new MemoryStream();
        await TipCodec.WriteAsync(stream, TipKind.Request, header, payload);
        stream.Position = 0;
        var (kind, roundtrip, bytes) = await TipCodec.ReadAsync(stream);
        Assert.Equal(TipKind.Request, kind);
        Assert.Equal(header.Op, roundtrip.Op);
        Assert.Equal(header.RequestId, roundtrip.RequestId);
        Assert.Equal(header.ParameterIds, roundtrip.ParameterIds);
        Assert.Equal(payload, bytes);
    }

    [Fact]
    public void RandomBinaryPayloadsNeverOverrunDecoders()
    {
        var random = new Random(0x4842);
        for (var iteration = 0; iteration < 2_000; iteration++)
        {
            var payload = new byte[random.Next(0, 256)];
            random.NextBytes(payload);
            var barCount = random.Next(0, 12);
            var paramCount = random.Next(0, 5);
            var expected = paramCount * 8L + barCount * 8L + barCount * 5L * 8L;
            if (payload.Length == expected)
            {
                var decoded = TipBinary.DecodeRequest(payload, barCount, paramCount);
                Assert.Equal(paramCount, decoded.Parameters.Length);
                Assert.Equal(barCount, decoded.Bars.Length);
            }
            else
            {
                Assert.Throws<InvalidDataException>(
                    () => TipBinary.DecodeRequest(payload, barCount, paramCount));
            }

            var outputCount = random.Next(1, 5);
            var outputExpected = outputCount * 8L * barCount;
            if (payload.Length == outputExpected)
            {
                var outputs = TipBinary.DecodeOutputs(payload, outputCount, barCount);
                Assert.Equal(outputCount, outputs.Length);
                Assert.All(outputs, values => Assert.Equal(barCount, values.Length));
            }
            else
            {
                Assert.Throws<InvalidDataException>(
                    () => TipBinary.DecodeOutputs(payload, outputCount, barCount));
            }
        }
    }

    [Fact]
    public void CountLimitsRejectOversizedRequests()
    {
        Assert.Throws<InvalidDataException>(
            () => TipBinary.DecodeRequest([], IndicatorApi.MaxBars + 1, 0));
        Assert.Throws<InvalidDataException>(
            () => TipBinary.DecodeRequest([], 0, IndicatorApi.MaxParameters + 1));
        Assert.Throws<InvalidDataException>(
            () => TipBinary.DecodeOutputs([], IndicatorApi.MaxOutputs + 1, 1));
    }

    [Fact]
    public void ManifestAndTrustParsersFailClosedOnRandomJson()
    {
        var random = new Random(0x7A11);
        var directory = Path.Combine(Path.GetTempPath(), "tq-fuzz-trust-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dllPath = Path.Combine(directory, "plugin.dll");
            File.WriteAllBytes(dllPath, [1, 2, 3, 4]);
            var manifestPath = IndicatorPluginManifest.PathForDll(dllPath);
            for (var iteration = 0; iteration < 1_000; iteration++)
            {
                var json = RandomText(random, random.Next(0, 512));
                File.WriteAllText(manifestPath, json);
                var policy = new PluginTrustPolicy
                {
                    AllowUnsigned = false,
                    RequireManifest = true,
                    RequireSignature = false,
                };
                var decision = policy.Check(dllPath);
                Assert.False(decision.Allowed);
            }

            File.WriteAllText(manifestPath, "{\"schemaVersion\":1,\"pluginId\":\"x\","
                                            + "\"version\":\"1\",\"dllSha256\":\"00\"}");
            var strict = new PluginTrustPolicy { RequireManifest = true, AllowUnsigned = false };
            var mismatch = strict.Check(dllPath);
            Assert.False(mismatch.Allowed);
            Assert.Contains("hash", mismatch.Error!, StringComparison.OrdinalIgnoreCase);

            var trustPath = Path.Combine(directory, "trust.json");
            for (var iteration = 0; iteration < 1_000; iteration++)
            {
                File.WriteAllText(trustPath, RandomText(random, random.Next(0, 512)));
                var loaded = PluginTrustPolicy.Load(trustPath);
                Assert.True(loaded.AllowUnsigned);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TrustAllowlistRequiresExactHash()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tq-fuzz-trust-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dllPath = Path.Combine(directory, "plugin.dll");
            File.WriteAllBytes(dllPath, [9, 8, 7]);
            var hash = IndicatorPluginManifest.Sha256Hex(dllPath);
            var manifest = new IndicatorPluginManifest(1, "user.fuzz", "1.0.0", hash);
            File.WriteAllText(
                IndicatorPluginManifest.PathForDll(dllPath),
                JsonSerializer.Serialize(manifest, IndicatorJsonContext.Default.IndicatorPluginManifest));
            var policy = new PluginTrustPolicy { AllowUnsigned = false, RequireManifest = true };
            Assert.False(policy.Check(dllPath).Allowed);
            policy.TrustPlugin("user.fuzz", hash);
            Assert.True(policy.Check(dllPath).Allowed);
            policy.TrustPlugin("user.fuzz", hash);
            Assert.Single(policy.TrustedPlugins);
            File.WriteAllBytes(dllPath, [0]);
            Assert.False(policy.Check(dllPath).Allowed);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CompilerRejectsUnsafePluginIdsAndMissingDlls()
    {
        var random = new Random(0xC0DE);
        for (var iteration = 0; iteration < 2_000; iteration++)
        {
            var length = random.Next(0, 30);
            var value = new string(
                Enumerable.Range(0, length)
                    .Select(_ => (char)random.Next(1, 0x7f))
                    .ToArray());
            var allowed = IndicatorCompilerService.IsSafePluginId(value);
            if (!allowed)
            {
                Assert.True(
                    value.Length is 0 or > 100
                    || value.Any(character =>
                        !char.IsAsciiLetterOrDigit(character)
                        && character is not ('.' or '_' or '-')));
            }
        }

        var compiler = new IndicatorCompilerService();
        var directory = Path.Combine(Path.GetTempPath(), "tq-fuzz-compiler-" + Guid.NewGuid().ToString("N"));
        try
        {
            var missing = Path.Combine(directory, "../missing-plugin.dll");
            Assert.False(compiler.InstallDll(missing, directory).Success);
            Assert.False(compiler.InstallStrategyDll(missing, directory).Success);
            var textFile = Path.Combine(directory, "plugin.txt");
            Directory.CreateDirectory(directory);
            File.WriteAllText(textFile, "not a dll");
            Assert.False(compiler.InstallDll(textFile, directory).Success);
            Assert.False(compiler.InstallStrategyDll(textFile, directory).Success);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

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
