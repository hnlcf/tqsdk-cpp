using System.Text.Json.Serialization;

namespace TqSdk.Contracts;

public sealed record AccountSnapshotDto
{
    public double? Balance { get; init; }
    public double? Available { get; init; }
    public double? Margin { get; init; }
    public double? FloatProfit { get; init; }
    public double? CloseProfit { get; init; }
    public double? Commission { get; init; }
    public double? RiskRatio { get; init; }
    public double? PositionProfit { get; init; }
    public double? Premium { get; init; }
    public double? FrozenCommission { get; init; }
    public double? FrozenMargin { get; init; }
    public double? FrozenPremium { get; init; }
    public double? Deposit { get; init; }
    public double? Withdraw { get; init; }
    public double? StaticBalance { get; init; }
    public double? PreBalance { get; init; }
    public string? Currency { get; init; }
}

public sealed record AccountInfoDto
{
    public string AccountId { get; init; } = "";
    public bool Ready { get; init; }
    public AccountSnapshotDto? Account { get; init; }
}

public sealed record AccountsResponseDto
{
    public string Default { get; init; } = "";
    public IReadOnlyList<AccountInfoDto> Accounts { get; init; } = [];
}

public sealed record PositionSnapshotDto
{
    public string InstrumentId { get; init; } = "";
    public string? ExchangeId { get; init; }
    public long? VolumeLong { get; init; }
    public long? VolumeShort { get; init; }
    public long? VolumeLongToday { get; init; }
    public long? VolumeShortToday { get; init; }
    public long? VolumeLongHis { get; init; }
    public long? VolumeShortHis { get; init; }
    public long? VolumeLongFrozenToday { get; init; }
    public long? VolumeLongFrozenHis { get; init; }
    public long? VolumeShortFrozenToday { get; init; }
    public long? VolumeShortFrozenHis { get; init; }
    public double? OpenPriceLong { get; init; }
    public double? OpenPriceShort { get; init; }
    public double? PositionPriceLong { get; init; }
    public double? PositionPriceShort { get; init; }
    public double? LastPrice { get; init; }
    public double? FloatProfitLong { get; init; }
    public double? FloatProfitShort { get; init; }
    public double? FloatProfit { get; init; }
    public double? PositionProfit { get; init; }
    public double? MarginLong { get; init; }
    public double? MarginShort { get; init; }
    public double? Margin { get; init; }
    public double? VolumeMultiple { get; init; }
    public double? PriceTick { get; init; }
    public int? PriceDecs { get; init; }
    public string? InstrumentName { get; init; }
}

public sealed record OrderSnapshotDto
{
    public string OrderId { get; init; } = "";
    public string InstrumentId { get; init; } = "";
    public string? ExchangeId { get; init; }
    public string? Direction { get; init; }
    public string? Offset { get; init; }
    public string? Status { get; init; }
    public string? LastMsg { get; init; }
    public double? LimitPrice { get; init; }
    public long? VolumeOrign { get; init; }
    public long? VolumeLeft { get; init; }
    public bool? IsDead { get; init; }
    public bool? IsError { get; init; }
    public long? InsertDateTime { get; init; }
    public double? TradePrice { get; init; }
    public string? OrderType { get; init; }
    public string? PriceType { get; init; }
    public string? TimeCond { get; init; }
    public string? VolumeCond { get; init; }
    public string? Advanced { get; init; }
    public string? ExchangeOrderId { get; init; }
}

public sealed record TradeSnapshotDto
{
    public string TradeId { get; init; } = "";
    public string? OrderId { get; init; }
    public string InstrumentId { get; init; } = "";
    public string? ExchangeId { get; init; }
    public string? Direction { get; init; }
    public string? Offset { get; init; }
    public double? Price { get; init; }
    public long? Volume { get; init; }
    public long? TradeDateTime { get; init; }
    public double? Commission { get; init; }
}

public sealed record TradingDataDto
{
    public AccountSnapshotDto? Account { get; init; }
    public Dictionary<string, PositionSnapshotDto>? Positions { get; init; }
    public Dictionary<string, OrderSnapshotDto>? Orders { get; init; }
    public Dictionary<string, TradeSnapshotDto>? Trades { get; init; }
}

public sealed record InsertOrderRequestDto
{
    public string InstrumentId { get; init; } = "";
    public string? ExchangeId { get; init; }
    public string Direction { get; init; } = "BUY";
    public string Offset { get; init; } = "OPEN";
    public string PriceType { get; init; } = "LIMIT";
    public double LimitPrice { get; init; }
    public string TimeCond { get; init; } = "GFD";
    public string VolumeCond { get; init; } = "ANY";
    public string Advanced { get; init; } = "NONE";
    public long Volume { get; init; } = 1;
    public long? MinVolume { get; init; }
    public string? OffsetLeg2 { get; init; }
}

public sealed record TradingCommandResponseDto
{
    public bool? Success { get; init; }
    public string? OrderId { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string>? OrderIds { get; init; }
    public IReadOnlyList<string>? Errors { get; init; }
}

public sealed record AlgoOrderRequestDto
{
    public InsertOrderRequestDto Order { get; init; } = new();
    public string Algo { get; init; } = "ICEBERG";
    public string PriceMode { get; init; } = "PASSIVE";
    public long DisplayVolume { get; init; } = 1;
    public int Levels { get; init; } = 2;
    public int DurationSec { get; init; } = 300;
    public int IntervalSec { get; init; } = 10;
    public double PriceOffsetTicks { get; init; }
    public int MaxChildren { get; init; } = 1000;
}

public sealed record AlgoSnapshotDto
{
    public string TaskId { get; init; } = "";
    public string Account { get; init; } = "";
    public string Algo { get; init; } = "";
    public string Status { get; init; } = "";
    public string Symbol { get; init; } = "";
    public string Direction { get; init; } = "";
    public string Offset { get; init; } = "";
    public long TargetVolume { get; init; }
    public long FilledVolume { get; init; }
    public long ChildrenSent { get; init; }
    public long ActiveVolume { get; init; }
    public int ActiveChildren { get; init; }
    public long ElapsedMs { get; init; }
    public string Message { get; init; } = "";
}

public sealed record AlgoCreateResponseDto
{
    public bool? Success { get; init; }
    public string? TaskId { get; init; }
    public string? Account { get; init; }
    public string? Algo { get; init; }
    public AlgoSnapshotDto? Snapshot { get; init; }
    public string? Error { get; init; }
}

public sealed record AlgoListResponseDto
{
    public string Account { get; init; } = "";
    public IReadOnlyList<AlgoSnapshotDto> Algos { get; init; } = [];
}

public sealed record AlgoCancelResponseDto
{
    public bool? Success { get; init; }
    public string? TaskId { get; init; }
    public string? Error { get; init; }
}

public sealed record FlattenRequestDto
{
    public string? Symbol { get; init; }
}

public sealed record ReversePositionRequestDto
{
    public string Symbol { get; init; } = "";
}

public sealed record RollPositionRequestDto
{
    public string FromSymbol { get; init; } = "";
    public string ToSymbol { get; init; } = "";
    public long Volume { get; init; }
}

public sealed record PreInsertCheckDto
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public double? Price { get; init; }
    public double? MarginPerLot { get; init; }
    public double? Margin { get; init; }
    public double? Commission { get; init; }
    public double? Available { get; init; }
    public long? MaxVolume { get; init; }
}

/// <summary>node /trading-status 快照；phase/session 来自交易日历或网关阶段。</summary>
public sealed record TradingStatusDto
{
    public string Phase { get; init; } = "";
    public bool Trading { get; init; }
    public bool ExpectedDisconnect { get; init; }
    public string TradingDay { get; init; } = "";
    public string Session { get; init; } = "";
    public long UpdatedAtNs { get; init; }
}

/// <summary>node /holiday/status：交易日历是否加载及数据源。</summary>
public sealed record HolidayStatusDto
{
    public bool Enabled { get; init; }
    public bool Loaded { get; init; }
    public string Source { get; init; } = "";
    public int Dates { get; init; }
    public int Version { get; init; }
}
