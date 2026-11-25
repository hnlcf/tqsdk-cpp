using System.Text;

namespace TqSdk.Desktop;

internal enum LogLevel
{
    Trace,
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>
/// 轻量、线程安全的客户端日志。日志同时写 stderr 和
/// `~/.local/share/tqsdk/board/logs/desktop-YYYYMMDD.log`。
///
/// 环境变量：
/// - `TQSDK_LOG_LEVEL`：trace/debug/info/warn/error，默认 info；
/// - `TQSDK_LOG_FILE`：覆盖日志文件路径；
/// - `TQSDK_LOG_CONSOLE=0`：关闭 stderr 输出。
///
/// 只在状态变化、用户操作和错误处记录；高频行情/渲染循环不要逐条打日志。
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private static readonly LogLevel Minimum = ParseLevel(
        Environment.GetEnvironmentVariable("TQSDK_LOG_LEVEL"));
    private static readonly bool ConsoleEnabled =
        Environment.GetEnvironmentVariable("TQSDK_LOG_CONSOLE") != "0";
    private static StreamWriter? _writer;
    private static DateOnly _writerDate;

    public static bool IsEnabled(LogLevel level) => level >= Minimum;

    public static void Trace(string category, string message) => Write(LogLevel.Trace, category, message, null);

    public static void Debug(string category, string message) => Write(LogLevel.Debug, category, message, null);

    public static void Info(string category, string message) => Write(LogLevel.Info, category, message, null);

    public static void Warn(string category, string message, Exception? exception = null) =>
        Write(LogLevel.Warn, category, message, exception);

    public static void Error(string category, string message, Exception? exception = null) =>
        Write(LogLevel.Error, category, message, exception);

    private static void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (!IsEnabled(level)) return;
        var timestamp = DateTimeOffset.Now;
        var builder = new StringBuilder(160)
            .Append(timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(" [")
            .Append(LevelText(level))
            .Append("] [")
            .Append(category)
            .Append("] ")
            .Append(message);
        if (exception is not null)
        {
            builder.AppendLine();
            builder.Append(exception);
        }
        var line = builder.ToString();

        lock (Gate)
        {
            if (ConsoleEnabled)
            {
                Console.Error.WriteLine(line);
                Console.Error.Flush();
            }
            try
            {
                EnsureWriter(timestamp);
                _writer?.WriteLine(line);
            }
            catch
            {
                // 日志失败不能影响交易主流程。
            }
        }
    }

    private static void EnsureWriter(DateTimeOffset timestamp)
    {
        var date = DateOnly.FromDateTime(timestamp.DateTime);
        if (_writer is not null && _writerDate == date) return;
        _writer?.Dispose();
        var path = Environment.GetEnvironmentVariable("TQSDK_LOG_FILE");
        if (string.IsNullOrWhiteSpace(path))
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "logs");
            Directory.CreateDirectory(directory);
            path = Path.Combine(directory, $"desktop-{date:yyyyMMdd}.log");
        }
        else
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }
        _writer = new StreamWriter(path, append: true, Encoding.UTF8) { AutoFlush = true };
        _writerDate = date;
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        _ => "error",
    };

    private static LogLevel ParseLevel(string? value) => value?.ToLowerInvariant() switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "warn" or "warning" => LogLevel.Warn,
        "error" => LogLevel.Error,
        _ => LogLevel.Info,
    };
}
