using System.Diagnostics;

namespace TqSdk.Desktop.Tests;

public sealed class LoggingTests
{
    [Fact]
    public void HighVolumeInfoLoggingReturnsImmediately()
    {
        AppLog.SetConsoleEnabled(false);
        var stopwatch = Stopwatch.StartNew();
        for (var index = 0; index < 2_000; index++)
        {
            AppLog.Info("AsyncLogTest", $"line {index}");
        }
        stopwatch.Stop();

        // 同步 AutoFlush 写 2 千行会明显超过 2 秒；异步队列应在毫秒级返回。
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"logging blocked caller for {stopwatch.Elapsed.TotalMilliseconds:F0} ms");

        // 等后台线程追上队列后再写唯一 marker，验证确实异步落盘。
        Assert.True(AppLog.Drain(TimeSpan.FromSeconds(10)));
        var marker = $"async-marker-{Guid.NewGuid():N}";
        AppLog.Info("AsyncLogTest", marker);
        AppLog.Flush(TimeSpan.FromSeconds(5));

        var path = Environment.GetEnvironmentVariable("TQSDK_LOG_FILE");
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "logs",
                $"desktop-{DateTime.Now:yyyyMMdd}.log");
        }
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        Assert.Contains(marker, reader.ReadToEnd());
    }
}
