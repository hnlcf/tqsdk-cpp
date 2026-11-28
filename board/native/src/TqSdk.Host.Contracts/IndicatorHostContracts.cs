namespace TqSdk.Host.Contracts;

/// <summary>编译器诊断；只在客户端 ↔ 编译进程之间传递，不属于插件接口。</summary>
public sealed record IndicatorCompileDiagnosticDto(
    string Severity,
    string Code,
    string Message,
    string? File,
    int Line,
    int Column);

/// <summary>源码编译/预编译 DLL 安装结果；只在客户端使用。</summary>
public sealed record IndicatorCompileResultDto(
    bool Success,
    bool Cached,
    string? DllPath,
    IndicatorCompileDiagnosticDto[] Diagnostics,
    string? Error,
    string? PluginId = null);
