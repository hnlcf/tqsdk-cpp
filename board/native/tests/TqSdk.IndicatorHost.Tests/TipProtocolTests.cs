using System.Buffers.Binary;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost.Tests;

public sealed class TipProtocolTests
{
    [Fact]
    public async Task FrameRoundTripsHeaderAndPayload()
    {
        var header = new TipHeader
        {
            Op = TipOps.List,
            RequestId = 42,
            Plugins =
            [
                new IndicatorDescriptor(
                    "test.ema",
                    "EMA",
                    "1.0.0",
                    IndicatorApi.Version,
                    [new IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 20, 1, 500)],
                    [new IndicatorOutputDescriptor("ema", "EMA", "main", IndicatorPlotKind.Line)]),
            ],
        };
        var payload = new byte[] { 1, 2, 3, 4 };
        await using var stream = new MemoryStream();
        await TipCodec.WriteAsync(stream, TipKind.Response, header, payload);
        stream.Position = 0;
        var (kind, decoded, decodedPayload) = await TipCodec.ReadAsync(stream);

        Assert.Equal(TipKind.Response, kind);
        Assert.Equal(TipOps.List, decoded.Op);
        Assert.Equal(42u, decoded.RequestId);
        Assert.Equal("test.ema", Assert.Single(decoded.Plugins!).Id);
        Assert.Equal(payload, decodedPayload);
    }

    [Fact]
    public void RequestBinaryRoundTripsBarsAndParameters()
    {
        var bars = new[]
        {
            new IndicatorBar(1_700_000_000_000, 1, 2, 0.5, 1.5, 10),
            new IndicatorBar(1_700_000_060_000, 1.5, 2.5, 1, 2, 20),
            new IndicatorBar(1_700_000_120_000, 2, 3, 1.5, 2.5, 30),
        };
        var payload = TipBinary.EncodeRequest([20, 60], bars);
        var (parameters, decodedBars) = TipBinary.DecodeRequest(
            payload,
            bars.Length,
            2);

        Assert.Equal(new[] { 20d, 60d }, parameters);
        Assert.Equal(bars, decodedBars);
    }

    [Fact]
    public void OutputBinaryRoundTripsChannels()
    {
        var outputs = new[]
        {
            new[] { 1d, 2d, 3d },
            new[] { 4d, 5d, 6d },
        };
        var payload = TipBinary.EncodeOutputs(outputs);
        var decoded = TipBinary.DecodeOutputs(payload, 2, 3);

        Assert.Equal(outputs[0], decoded[0]);
        Assert.Equal(outputs[1], decoded[1]);
    }

    [Fact]
    public void BinaryPayloadRejectsWrongLength()
    {
        Assert.Throws<InvalidDataException>(
            () => TipBinary.DecodeRequest(new byte[8], 2, 1));
        Assert.Throws<InvalidDataException>(
            () => TipBinary.DecodeOutputs(new byte[8], 2, 1));
    }

    [Fact]
    public async Task FrameRejectsBadMagic()
    {
        var bytes = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0xDEADBEEF);
        using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await TipCodec.ReadAsync(stream));
    }
}
