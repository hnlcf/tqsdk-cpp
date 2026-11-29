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
    public double? BidPrice2 { get; init; }
    public double? AskPrice2 { get; init; }
    public double? BidPrice3 { get; init; }
    public double? AskPrice3 { get; init; }
    public double? BidPrice4 { get; init; }
    public double? AskPrice4 { get; init; }
    public double? BidPrice5 { get; init; }
    public double? AskPrice5 { get; init; }
    public long? BidVolume1 { get; init; }
    public long? AskVolume1 { get; init; }
    public long? BidVolume2 { get; init; }
    public long? AskVolume2 { get; init; }
    public long? BidVolume3 { get; init; }
    public long? AskVolume3 { get; init; }
    public long? BidVolume4 { get; init; }
    public long? AskVolume4 { get; init; }
    public long? BidVolume5 { get; init; }
    public long? AskVolume5 { get; init; }
    public long? Volume { get; init; }
    public double? OpenInterest { get; init; }
    public double? PreOpenInterest { get; init; }
    public double? Open { get; init; }
    [JsonPropertyName("highest")]
    public double? Highest { get; init; }
    [JsonPropertyName("lowest")]
    public double? Lowest { get; init; }
    public double? PreClose { get; init; }
    public double? PreSettlement { get; init; }
    public double? UpperLimit { get; init; }
    public double? LowerLimit { get; init; }
    public double? PriceTick { get; init; }
    public int? PriceDecs { get; init; }
    public double? VolumeMultiple { get; init; }
    public string? InstrumentName { get; init; }
}

public sealed record InstrumentDto
{
    [JsonPropertyName("class")]
    public string ClassName { get; init; } = "";

    public string InstrumentId { get; init; } = "";
    public string ExchangeId { get; init; } = "";
    public string InsId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Product { get; init; } = "";
    public string ProductId { get; init; } = "";
    public string ProductName { get; init; } = "";
    [JsonPropertyName("product_short_name")]
    public string ProductShortName { get; init; } = "";
    /// <summary>node catalog 提供的搜索别名，例如 MAzs,jczs,jiachunzs。</summary>
    [JsonPropertyName("py")]
    public string? Py { get; init; }
    public string? UnderlyingProduct { get; init; }
    public string? UnderlyingSymbol { get; init; }
    public string? OptionClass { get; init; }
    public double? StrikePrice { get; init; }
    public double? ExpireDatetime { get; init; }
    public bool Expired { get; init; }
    public int? DeliveryMonth { get; init; }
    public int? DeliveryYear { get; init; }
    public double? LastPrice { get; init; }
    public double? OpenInterest { get; init; }
    public double? PreVolume { get; init; }
    public double? VolumeMultiple { get; init; }
    public double? PriceTick { get; init; }
    public int? PriceDecs { get; init; }
    public double? Margin { get; init; }
    public double? Commission { get; init; }
    public double? CommissionRate { get; init; }
    public double? MarginRate { get; init; }
}

public sealed record CatalogStatusDto
{
    public bool Enabled { get; init; }
    public bool Loaded { get; init; }
    public string? Source { get; init; }
    public string? File { get; init; }
    public string? Url { get; init; }
    public int Total { get; init; }
    public int Active { get; init; }
    public int Futures { get; init; }
    public int Options { get; init; }
    public long LoadedAt { get; init; }
    public int RefreshIntervalSec { get; init; }
}

public sealed record CatalogResponseDto
{
    public IReadOnlyList<InstrumentDto> Instruments { get; init; } = [];
    public int Count { get; init; }
    public CatalogStatusDto? Catalog { get; init; }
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


public sealed record OptionProductDto
{
    public string Exchange { get; init; } = "";
    public string Product { get; init; } = "";
    public string ProductName { get; init; } = "";
    public string UnderlyingSymbol { get; init; } = "";
    public double? ExpireDatetime { get; init; }
    public int Calls { get; init; }
    public int Puts { get; init; }

    public override string ToString() => $"{UnderlyingSymbol} · {ProductName}";
}

public sealed record OptionProductsResponseDto
{
    public IReadOnlyList<OptionProductDto> Products { get; init; } = [];
}

public sealed record OptionChainItemDto
{
    public string InstrumentId { get; init; } = "";
    public string Name { get; init; } = "";
    public string OptionClass { get; init; } = "";
    public double? StrikePrice { get; init; }
    public double? ExpireDatetime { get; init; }
    public int? PriceDecs { get; init; }
    public QuoteDto? Quote { get; init; }
}

public sealed record OptionChainResponseDto
{
    public string Underlying { get; init; } = "";
    public string ProductName { get; init; } = "";
    public double? ExpireDatetime { get; init; }
    public QuoteDto? UnderlyingQuote { get; init; }
    public IReadOnlyList<OptionChainItemDto> Calls { get; init; } = [];
    public IReadOnlyList<OptionChainItemDto> Puts { get; init; } = [];
}

public sealed record OptionGreeksDto
{
    public double? Delta { get; init; }
    public double? Gamma { get; init; }
    public double? Theta { get; init; }
    public double? Vega { get; init; }
    public double? Rho { get; init; }
}

public sealed record OptionAnalyticsRowDto
{
    public string InstrumentId { get; init; } = "";
    public string Right { get; init; } = "";
    public double? Strike { get; init; }
    public double? ImpliedVolatility { get; init; }
    public OptionGreeksDto? Greeks { get; init; }
}

public sealed record OptionSurfaceRowDto
{
    public string InstrumentId { get; init; } = "";
    public string Right { get; init; } = "";
    public double? Strike { get; init; }
    public double? TimeToExpiry { get; init; }
    public double? MarketPrice { get; init; }
    public double? ImpliedVolatility { get; init; }
    public double? Price { get; init; }
    public double? Intrinsic { get; init; }
    public double? TimeValue { get; init; }
    public OptionGreeksDto? Greeks { get; init; }
}

public sealed record OptionSurfaceExpiryDto
{
    public double? ExpireDatetime { get; init; }
    public double? TimeToExpiry { get; init; }
    public double? AtmStrike { get; init; }
    public IReadOnlyList<OptionSurfaceRowDto> Rows { get; init; } = [];
}

public sealed record OptionSurfaceResponseDto
{
    public string Underlying { get; init; } = "";
    public double? Spot { get; init; }
    public double? Rate { get; init; }
    public double? Dividend { get; init; }
    public string Model { get; init; } = "";
    public int Steps { get; init; }
    public IReadOnlyList<OptionSurfaceExpiryDto> Expiries { get; init; } = [];
}

public sealed record OptionAnalyticsResponseDto
{
    public string Underlying { get; init; } = "";
    public double? Spot { get; init; }
    public double? AtmStrike { get; init; }
    public IReadOnlyList<OptionAnalyticsRowDto> Rows { get; init; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(KlineResponseDto))]
[JsonSerializable(typeof(InstrumentDto))]
[JsonSerializable(typeof(CatalogResponseDto))]
[JsonSerializable(typeof(QuoteDto))]
[JsonSerializable(typeof(SubscribeRequestDto))]
[JsonSerializable(typeof(StreamEnvelopeDto))]
[JsonSerializable(typeof(OptionProductDto))]
[JsonSerializable(typeof(OptionProductsResponseDto))]
[JsonSerializable(typeof(OptionChainItemDto))]
[JsonSerializable(typeof(OptionChainResponseDto))]
[JsonSerializable(typeof(OptionGreeksDto))]
[JsonSerializable(typeof(OptionAnalyticsRowDto))]
[JsonSerializable(typeof(OptionAnalyticsResponseDto))]
[JsonSerializable(typeof(OptionSurfaceRowDto))]
[JsonSerializable(typeof(OptionSurfaceExpiryDto))]
[JsonSerializable(typeof(OptionSurfaceResponseDto))]
[JsonSerializable(typeof(AccountSnapshotDto))]
[JsonSerializable(typeof(AccountsResponseDto))]
[JsonSerializable(typeof(IpcEndpointDto))]
[JsonSerializable(typeof(AccountRegistrationRequestDto))]
[JsonSerializable(typeof(AccountMutationResponseDto))]
[JsonSerializable(typeof(PortfolioAccountDto))]
[JsonSerializable(typeof(PortfolioTotalsDto))]
[JsonSerializable(typeof(PortfolioResponseDto))]
[JsonSerializable(typeof(SettlementDto))]
[JsonSerializable(typeof(SettlementConfirmStatusDto))]
[JsonSerializable(typeof(SettlementConfirmRequestDto))]
[JsonSerializable(typeof(TransferBankDto))]
[JsonSerializable(typeof(TransferBanksResponseDto))]
[JsonSerializable(typeof(TransferLimitsDto))]
[JsonSerializable(typeof(BankRegistrationDto))]
[JsonSerializable(typeof(BankRegistrationResponseDto))]
[JsonSerializable(typeof(BankBalanceRequestDto))]
[JsonSerializable(typeof(BankBalanceDto))]
[JsonSerializable(typeof(TransferRequestDto))]
[JsonSerializable(typeof(TransferResultDto))]
[JsonSerializable(typeof(TransferSerialItemDto))]
[JsonSerializable(typeof(TransferSerialResponseDto))]
[JsonSerializable(typeof(TradingStatusDto))]
[JsonSerializable(typeof(HolidayStatusDto))]
[JsonSerializable(typeof(PositionSnapshotDto))]
[JsonSerializable(typeof(OrderSnapshotDto))]
[JsonSerializable(typeof(TradeSnapshotDto))]
[JsonSerializable(typeof(TradingDataDto))]
[JsonSerializable(typeof(InsertOrderRequestDto))]
[JsonSerializable(typeof(TradingCommandResponseDto))]
[JsonSerializable(typeof(PreInsertCheckDto))]
[JsonSerializable(typeof(FlattenRequestDto))]
[JsonSerializable(typeof(ReversePositionRequestDto))]
[JsonSerializable(typeof(RollPositionRequestDto))]
[JsonSerializable(typeof(AlgoOrderRequestDto))]
[JsonSerializable(typeof(AlgoSnapshotDto))]
[JsonSerializable(typeof(AlgoCreateResponseDto))]
[JsonSerializable(typeof(AlgoListResponseDto))]
[JsonSerializable(typeof(AlgoCancelResponseDto))]
public partial class ContractsJsonContext : JsonSerializerContext;
