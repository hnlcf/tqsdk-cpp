using System.Text.Json;
using System.Text.Json.Serialization;

namespace TqSdk.Contracts;

public sealed record KlineBarDto
{
    [JsonPropertyName("datetime")]
    public long DateTime { get; init; }

    public double Open { get; init; }
    public double High { get; init; }
    public double Low { get; init; }
    public double Close { get; init; }
    public double Volume { get; init; }
    public long? OpenOi { get; init; }
    public long? CloseOi { get; init; }
}

public sealed record KlineResponseDto
{
    public string Symbol { get; init; } = "";
    public long DurationNs { get; init; }
    public IReadOnlyList<KlineBarDto> Bars { get; init; } = [];
    public string? Adjust { get; init; }
    public bool Adjusted { get; init; }
    public string? AdjustError { get; init; }
    public IReadOnlyList<string>? AdjustWarnings { get; init; }
    public bool HasMore { get; init; }
    public long? NextBefore { get; init; }
    public string? Source { get; init; }
    public int? Limit { get; init; }
}

/// <summary>
/// Sparse quote payload. Missing or null fields must not overwrite the last
/// effective value in the client-side quote book.
/// </summary>
public sealed record QuoteDto
{
    [JsonPropertyName("instrument_id")]
    public string? InstrumentId { get; init; }

    [JsonPropertyName("datetime")]
    public string? DateTime { get; init; }
    public double? LastPrice { get; init; }
    public double? BidPrice1 { get; init; }
    public double? AskPrice1 { get; init; }
    public long? BidVolume1 { get; init; }
    public long? AskVolume1 { get; init; }
    public long? Volume { get; init; }
    public double? OpenInterest { get; init; }
    public double? Open { get; init; }
    public double? High { get; init; }
    public double? Low { get; init; }
    public double? PreClose { get; init; }
    public double? PreSettlement { get; init; }
    public double? UpperLimit { get; init; }
    public double? LowerLimit { get; init; }
    public double? PriceTick { get; init; }
    public int? PriceDecs { get; init; }
    public double? VolumeMultiple { get; init; }
    public string? InstrumentName { get; init; }
}

public sealed record KlineSubscriptionDto
{
    public string Symbol { get; init; } = "";
    public long DurationNs { get; init; }
    public int? ViewWidth { get; init; }
}

public sealed record SubscribeRequestDto
{
    public string Op { get; init; } = "subscribe";
    public IReadOnlyList<string> Symbols { get; init; } = [];
    public IReadOnlyList<KlineSubscriptionDto> Klines { get; init; } = [];
    public IReadOnlyList<string> Topics { get; init; } = [];
    public bool? Release { get; init; }
}

public sealed record StreamEnvelopeDto
{
    public string Type { get; init; } = "";
    public JsonElement Data { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(KlineResponseDto))]
[JsonSerializable(typeof(QuoteDto))]
[JsonSerializable(typeof(SubscribeRequestDto))]
[JsonSerializable(typeof(StreamEnvelopeDto))]
public partial class ContractsJsonContext : JsonSerializerContext;
