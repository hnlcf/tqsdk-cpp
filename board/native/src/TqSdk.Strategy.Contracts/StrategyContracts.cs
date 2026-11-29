using System.Text.Json.Serialization;

namespace TqSdk.Strategy.Contracts;

public enum StrategyIntentKind
{
    /// <summary>目标净持仓；正数多头，负数空头，0 平仓。</summary>
    TargetPosition,
    Open,
    Close,
    CancelAll,
    Log,
}

public enum StrategyEventKind
{
    Bar,
    Tick,
    OrderUpdate,
    Timer,
    Shutdown,
}

public sealed record StrategyParameterDescriptor(
    string Id,
    string Label,
    double Default,
    double Min,
    double Max,
    double Step = 1);

public enum StrategyPlotPane
{
    Main,
    Sub,
}

/// <summary>
/// 策略声明自己使用的指标线；客户端只负责按这些元数据画图，不推断策略逻辑。
/// Id 在单次策略运行内唯一，Color 为 #RRGGBB（可选）。
/// </summary>
public sealed record StrategyPlotDescriptor(
    string Id,
    string Title,
    StrategyPlotPane Pane = StrategyPlotPane.Main,
    string? Color = null);

public sealed record StrategyPlotSample(
    string PlotId,
    double Value);

public sealed record StrategyDescriptor(
    string Id,
    string Name,
    string Version,
    int ApiVersion,
    StrategyParameterDescriptor[] Parameters,
    string[] Symbols)
{
    /// <summary>可选图表声明；旧策略不提供时客户端只画 K 线和买卖点。</summary>
    public IReadOnlyList<StrategyPlotDescriptor> Plots { get; init; } = [];
}

public sealed record StrategyBar(
    long TimeMs,
    double Open,
    double High,
    double Low,
    double Close,
    double Volume);

public sealed record StrategyState(
    string Symbol,
    double Position,
    double Equity,
    long UpdatedMs);

public sealed record StrategyEvent(
    StrategyEventKind Kind,
    string Symbol,
    StrategyBar? Bar,
    StrategyState State,
    string? Text = null);

public sealed record StrategyIntent(
    StrategyIntentKind Kind,
    string Symbol,
    double Quantity,
    string? Reason = null,
    string? Text = null);

public sealed record StrategyDecision(
    IReadOnlyList<StrategyIntent> Intents,
    string? Log = null)
{
    /// <summary>当前 bar 的指标采样；客户端按 PlotId 累积成曲线。</summary>
    public IReadOnlyList<StrategyPlotSample>? Plots { get; init; }
}

/// <summary>
/// 策略只能产生意图；执行、风控、账户权限和审计全部由客户端负责。
/// host 不引用交易客户端，也不能创建订单。
/// </summary>
public interface IStrategyPlugin
{
    StrategyDescriptor Descriptor { get; }

    void Start(IReadOnlyDictionary<string, double> parameters);

    StrategyDecision OnEvent(StrategyEvent value, CancellationToken cancellationToken);

    void Stop();
}

public static class StrategyApi
{
    public const int Version = 1;
    public const int MaxParameters = 8;
    public const int MaxSymbols = 8;
    public const int MaxPlots = 8;

    public static bool IsCompatible(StrategyDescriptor descriptor) =>
        descriptor.ApiVersion == Version
        && !string.IsNullOrWhiteSpace(descriptor.Id)
        && descriptor.Parameters.Length <= MaxParameters
        && descriptor.Symbols.Length is > 0 and <= MaxSymbols
        && (descriptor.Plots?.Count ?? 0) <= MaxPlots;
}

public static class StrategyOps
{
    public const string Hello = "hello";
    public const string List = "list";
    public const string Start = "start";
    public const string Event = "event";
    public const string Stop = "stop";
    public const string Shutdown = "shutdown";
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StrategyDescriptor[]))]
[JsonSerializable(typeof(StrategyEvent))]
[JsonSerializable(typeof(StrategyDecision))]
[JsonSerializable(typeof(StrategyPlotSample[]))]
[JsonSerializable(typeof(Dictionary<string, double>))]
public partial class StrategyJsonContext : JsonSerializerContext;
