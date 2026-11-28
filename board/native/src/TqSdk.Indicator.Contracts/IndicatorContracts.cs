namespace TqSdk.Indicator.Contracts;

/// <summary>指标输入的一根 K 线；时间使用 Unix 毫秒。</summary>
public readonly record struct IndicatorBar(
    long TimeMs,
    double Open,
    double High,
    double Low,
    double Close,
    double Volume);

public enum IndicatorParameterKind
{
    Int,
    Float,
    Bool,
    Enum,
}

public enum IndicatorPlotKind
{
    Line,
    Histogram,
    Band,
}

public sealed record IndicatorParameterDescriptor(
    string Id,
    string Label,
    IndicatorParameterKind Kind,
    double Default,
    double Min,
    double Max,
    double Step = 1);

public sealed record IndicatorOutputDescriptor(
    string Id,
    string Title,
    string Pane,
    IndicatorPlotKind Plot,
    string? ColorDark = null,
    string? ColorLight = null,
    int Channels = 1);

/// <summary>插件自描述；客户端只通过 host 获取该对象。</summary>
public sealed record IndicatorDescriptor(
    string Id,
    string Name,
    string Version,
    int ApiVersion,
    IndicatorParameterDescriptor[] Parameters,
    IndicatorOutputDescriptor[] Outputs);

/// <summary>
/// 指标插件需要实现的唯一接口（语言中立：F#/C# 等 .NET 程序集均可）。
/// 插件只能做纯计算，不得访问 UI、网络、交易接口。
/// </summary>
public interface IIndicatorPlugin
{
    IndicatorDescriptor Descriptor { get; }

    double[][] Compute(
        IReadOnlyList<IndicatorBar> bars,
        IReadOnlyDictionary<string, double> parameters,
        CancellationToken cancellationToken);
}

public static class IndicatorApi
{
    public const int Version = 1;
    public const int MaxBars = 20_000;
    public const int MaxParameters = 8;
    public const int MaxOutputs = 16;
    public const int MaxSubPanes = 2;

    public static bool IsCompatible(IndicatorDescriptor descriptor) =>
        descriptor.ApiVersion == Version
        && !string.IsNullOrWhiteSpace(descriptor.Id)
        && descriptor.Parameters.Length <= MaxParameters
        && descriptor.Outputs.Length is > 0 and <= MaxOutputs;
}
public sealed record IndicatorCompileDiagnosticDto(
    string Severity,
    string Code,
    string Message,
    string? File,
    int Line,
    int Column);

public sealed record IndicatorCompileResultDto(
    bool Success,
    bool Cached,
    string? DllPath,
    IndicatorCompileDiagnosticDto[] Diagnostics,
    string? Error,
    string? PluginId = null);
