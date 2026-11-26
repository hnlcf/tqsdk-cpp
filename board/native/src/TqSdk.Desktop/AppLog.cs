using System.Text;
using System.Threading.Channels;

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
/// 轻量、线程安全的异步客户端日志。
///
/// 调用线程只负责格式化并入队，stderr/文件写入由单一后台线程完成，
/// 因此行情/渲染线程即使碰到大量日志也不会被磁盘或终端 I/O 阻塞。
/// 队列满时丢弃新日志并记录丢弃计数，绝不阻塞业务线程。
///
/// 环境变量：
/// - `TQSDK_LOG_LEVEL`：trace/debug/info/warn/error，默认 info；
/// - `TQSDK_LOG_FILE`：覆盖日志文件路径；
/// - `TQSDK_LOG_CONSOLE=0`：关闭 stderr 输出；
/// - `TQSDK_LOG_QUEUE`：队列容量，默认 8192。
/// </summary>
internal static class AppLog
{
    private static readonly LogLevel Minimum = ParseLevel(
        Environment.GetEnvironmentVariable("TQSDK_LOG_LEVEL"));
    private static readonly bool ConsoleEnabled =
        Environment.GetEnvironmentVariable("TQSDK_LOG_CONSOLE") != "0";
    private static readonly int QueueCapacity = ParseQueueCapacity(
        Environment.GetEnvironmentVariable("TQSDK_LOG_QUEUE"));
    private static readonly Channel<string> Queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });
    private static readonly Lazy<bool> WriterStarted = new(
        StartWriter,
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ManualResetEventSlim Drained = new(false);
    private static StreamWriter? _writer;
    private static DateOnly _writerDate;
    private static long _dropped;

    public static bool IsEnabled(LogLevel level) => level >= Minimum;

    public static void Trace(string category, string message) => Write(LogLevel.Trace, category, message, null);

    public static void Debug(string category, string message) => Write(LogLevel.Debug, category, message, null);

    public static void Info(string category, string message) => Write(LogLevel.Info, category, message, null);

    public static void Warn(string category, string message, Exception? exception = null) =>
        Write(LogLevel.Warn, category, message, exception);

    public static void Error(string category, string message, Exception? exception = null) =>
        Write(LogLevel.Error, category, message, exception);

    /// <summary>进程退出/测试时尝试排空队列；超时后直接返回，不阻塞关闭流程。</summary>
    internal static void Flush(TimeSpan timeout)
    {
        if (!WriterStarted.IsValueCreated) return;
        Queue.Writer.TryComplete();
        Drained.Wait(timeout);
    }

    private static void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (!IsEnabled(level)) return;
        _ = WriterStarted.Value;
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
        if (!Queue.Writer.TryWrite(builder.ToString()))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    private static bool StartWriter()
    {
        var thread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "tqsdk-log-writer",
        };
        thread.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(TimeSpan.FromSeconds(1));
        return true;
    }

    private static void WriterLoop()
    {
        var reader = Queue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            var wrote = false;
            while (reader.TryRead(out var line))
            {
                WriteLine(line);
                wrote = true;
            }
            var dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
            {
                WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [warn] [Log] dropped {dropped} messages (queue full)");
                wrote = true;
            }
            if (wrote)
            {
                try
                {
                    _writer?.Flush();
                }
                catch
                {
                    // 日志失败不能影响交易主流程。
                }
            }
        }
        try
        {
            _writer?.Flush();
        }
        catch
        {
            // 日志失败不能影响交易主流程。
        }
        Drained.Set();
    }

    private static void WriteLine(string line)
    {
        if (ConsoleEnabled)
        {
            try
            {
                Console.Error.WriteLine(line);
            }
            catch
            {
                // 终端已关闭时忽略。
            }
        }
        try
        {
            EnsureWriter(DateTimeOffset.Now);
            _writer?.WriteLine(line);
        }
        catch
        {
            // 日志失败不能影响交易主流程。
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
        _writer = new StreamWriter(path, append: true, Encoding.UTF8) { AutoFlush = false };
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

    private static int ParseQueueCapacity(string? value) =>
        int.TryParse(value, out var capacity) && capacity >= 128
            ? Math.Min(capacity, 1_000_000)
            : 8192;
}
