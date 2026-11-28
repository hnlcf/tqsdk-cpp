using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using TqSdk.Indicator.Contracts;

namespace TqSdk.Host.Contracts;

public enum TipKind : ushort
{
    Request = 1,
    Response = 2,
    Event = 3,
}

public sealed class TipHeader
{
    public string Op { get; set; } = "";
    public string? Token { get; set; }
    public uint RequestId { get; set; }
    public string? PluginId { get; set; }
    public int BarCount { get; set; }
    public int ParamCount { get; set; }
    public string[]? ParameterIds { get; set; }
    public int OutputCount { get; set; }
    public long BarVersion { get; set; }
    public int ProtocolVersion { get; set; }
    public int ApiVersion { get; set; }
    public string? HostVersion { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public IndicatorDescriptor[]? Plugins { get; set; }
    public string[]? LoadErrors { get; set; }
}

public static class TipOps
{
    public const string Hello = "hello";
    public const string List = "list";
    public const string Compute = "compute";
    public const string Cancel = "cancel";
    public const string Uninstall = "uninstall";
    public const string Shutdown = "shutdown";
}

public static class TipErrorCodes
{
    public const string BadRequest = "BAD_REQUEST";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string NotFound = "NOT_FOUND";
    public const string Limit = "LIMIT";
    public const string Timeout = "TIMEOUT";
    public const string Plugin = "PLUGIN_ERROR";
    public const string AssemblyLoad = "ASSEMBLY_LOAD";
    public const string Descriptor = "DESCRIPTOR_MISMATCH";
    public const string Internal = "INTERNAL";
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TipHeader))]
[JsonSerializable(typeof(IndicatorDescriptor[]))]
[JsonSerializable(typeof(IndicatorCompileResultDto))]
[JsonSerializable(typeof(IndicatorPluginManifest))]
public partial class IndicatorJsonContext : JsonSerializerContext;

/// <summary>
/// TIP1：12 字节固定头 + UTF-8 JSON header + 二进制 payload。
/// </summary>
public static class TipCodec
{
    public const uint Magic = 0x31504954; // "TIP1" little-endian
    public const ushort Version = 1;
    public const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int FixedHeaderBytes = 12;

    public static async Task WriteAsync(
        Stream stream,
        TipKind kind,
        TipHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        var headerJson = JsonSerializer.SerializeToUtf8Bytes(
            header,
            IndicatorJsonContext.Default.TipHeader);
        var total = FixedHeaderBytes + headerJson.Length + 4 + payload.Length;
        if (total > MaxFrameBytes)
        {
            throw new InvalidDataException($"TIP1 frame exceeds {MaxFrameBytes} bytes");
        }

        var prefix = new byte[FixedHeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix.AsSpan(6, 2), (ushort)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(8, 4), (uint)headerJson.Length);

        var length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);

        await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(headerJson, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(length, cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(TipKind Kind, TipHeader Header, byte[] Payload)> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var prefix = new byte[FixedHeaderBytes];
        await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(0, 4)) != Magic)
        {
            throw new InvalidDataException("bad TIP1 magic");
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(4, 2)) != Version)
        {
            throw new InvalidDataException("unsupported TIP1 version");
        }
        var kind = (TipKind)BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(6, 2));
        var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(8, 4));
        if (headerLength is 0 or > 1024 * 1024)
        {
            throw new InvalidDataException("invalid TIP1 header length");
        }
        var headerBytes = new byte[headerLength];
        await stream.ReadExactlyAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        var header = JsonSerializer.Deserialize(
                         headerBytes,
                         IndicatorJsonContext.Default.TipHeader)
                     ?? throw new InvalidDataException("empty TIP1 header");

        var lengthBytes = new byte[4];
        await stream.ReadExactlyAsync(lengthBytes, cancellationToken).ConfigureAwait(false);
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes);
        if (payloadLength > MaxFrameBytes
            || FixedHeaderBytes + headerLength + 4L + payloadLength > MaxFrameBytes)
        {
            throw new InvalidDataException("TIP1 payload exceeds limit");
        }
        var payload = new byte[payloadLength];
        if (payloadLength > 0)
        {
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        return (kind, header, payload);
    }
}

/// <summary>TIP1 二进制 payload：参数/OHLCV 为小端 f64，时间为小端 i64。</summary>
public static class TipBinary
{
    public static byte[] EncodeRequest(
        IReadOnlyList<double> parameters,
        IReadOnlyList<IndicatorBar> bars)
    {
        if (bars.Count > IndicatorApi.MaxBars) throw new InvalidDataException("too many bars");
        if (parameters.Count > IndicatorApi.MaxParameters) throw new InvalidDataException("too many params");
        var payload = new byte[parameters.Count * 8 + bars.Count * 8 + bars.Count * 5 * 8];
        var offset = 0;
        foreach (var value in parameters)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(offset, 8), value);
            offset += 8;
        }
        foreach (var bar in bars)
        {
            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(offset, 8), bar.TimeMs);
            offset += 8;
        }
        for (var field = 0; field < 5; field++)
        {
            foreach (var bar in bars)
            {
                var value = field switch
                {
                    0 => bar.Open,
                    1 => bar.High,
                    2 => bar.Low,
                    3 => bar.Close,
                    _ => bar.Volume,
                };
                BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(offset, 8), value);
                offset += 8;
            }
        }
        return payload;
    }

    public static (double[] Parameters, IndicatorBar[] Bars) DecodeRequest(
        ReadOnlySpan<byte> payload,
        int barCount,
        int paramCount)
    {
        ValidateCounts(barCount, paramCount);
        var expected = paramCount * 8L + barCount * 8L + barCount * 5L * 8L;
        if (payload.Length != expected)
        {
            throw new InvalidDataException($"request payload length {payload.Length} != {expected}");
        }
        var parameters = new double[paramCount];
        var offset = 0;
        for (var index = 0; index < paramCount; index++)
        {
            parameters[index] = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(offset, 8));
            offset += 8;
        }
        var times = new long[barCount];
        for (var index = 0; index < barCount; index++)
        {
            times[index] = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, 8));
            offset += 8;
        }
        var fields = new double[5][];
        for (var field = 0; field < 5; field++)
        {
            fields[field] = new double[barCount];
            for (var index = 0; index < barCount; index++)
            {
                fields[field][index] = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(offset, 8));
                offset += 8;
            }
        }
        var bars = new IndicatorBar[barCount];
        for (var index = 0; index < barCount; index++)
        {
            bars[index] = new IndicatorBar(
                times[index],
                fields[0][index],
                fields[1][index],
                fields[2][index],
                fields[3][index],
                fields[4][index]);
        }
        return (parameters, bars);
    }

    public static byte[] EncodeOutputs(IReadOnlyList<double[]> channels)
    {
        if (channels.Count is 0 or > IndicatorApi.MaxOutputs)
        {
            throw new InvalidDataException("invalid output channel count");
        }
        var barCount = channels[0].Length;
        if (channels.Any(channel => channel.Length != barCount))
        {
            throw new InvalidDataException("output channels have different lengths");
        }
        var payload = new byte[channels.Count * barCount * 8L];
        var offset = 0;
        foreach (var channel in channels)
        {
            foreach (var value in channel)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(offset, 8), value);
                offset += 8;
            }
        }
        return payload;
    }

    public static double[][] DecodeOutputs(
        ReadOnlySpan<byte> payload,
        int outputCount,
        int barCount)
    {
        ValidateCounts(barCount, paramCount: 0);
        if (outputCount is 0 or > IndicatorApi.MaxOutputs)
        {
            throw new InvalidDataException("invalid output channel count");
        }
        var expected = outputCount * 8L * barCount;
        if (payload.Length != expected)
        {
            throw new InvalidDataException($"output payload length {payload.Length} != {expected}");
        }
        var result = new double[outputCount][];
        var offset = 0;
        for (var channel = 0; channel < outputCount; channel++)
        {
            var values = new double[barCount];
            for (var index = 0; index < barCount; index++)
            {
                values[index] = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(offset, 8));
                offset += 8;
            }
            result[channel] = values;
        }
        return result;
    }

    private static void ValidateCounts(int barCount, int paramCount)
    {
        if (barCount is < 0 or > IndicatorApi.MaxBars
            || paramCount is < 0 or > IndicatorApi.MaxParameters)
        {
            throw new InvalidDataException("bar/param count exceeds limit");
        }
    }
}
