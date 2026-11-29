using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TqSdk.MarketData.Client;

namespace TqSdk.MarketData.Client.Tests;

/// <summary>
/// 1,000 diffs/s 数据路径基线：使用与 MarketStreamClient 相同的
/// JsonDocument→MarketStreamProtocol→QuoteBook 路径，不启动真实 WS。
/// 该测试归入 Performance 类别，不阻塞常规 CI 门禁。
/// </summary>
public sealed class MarketReplayPerformanceTests
{
    [Fact]
    [Trait("Category", "Performance")]
    public void ParsesThousandSparseDiffsPerSecond()
    {
        const int targetPerSecond = 1_000;
        const int seconds = 3;
        var symbols = Enumerable.Range(0, 20)
            .Select(index => $"SHFE.rb{2701 + index}")
            .ToArray();
        var book = new QuoteBook();
        var random = new Random(0x1000);
        var durations = new List<double>(targetPerSecond * seconds);
        var stopwatch = Stopwatch.StartNew();
        var produced = 0L;
        var nextAt = 0.0;
        var interval = 1.0 / targetPerSecond;
        while (stopwatch.Elapsed.TotalSeconds < seconds)
        {
            var now = stopwatch.Elapsed.TotalSeconds;
            while (now >= nextAt)
            {
                var index = (int)(produced % symbols.Length);
                var price = 3_000 + random.Next(-20, 21) * 0.5;
                var json = new StringBuilder(160)
                    .Append("{\"type\":\"diff\",\"data\":{\"quotes\":{\"")
                    .Append(symbols[index])
                    .Append("\":{\"last_price\":")
                    .Append(price.ToString("F2", CultureInfo.InvariantCulture))
                    .Append(",\"volume\":")
                    .Append(produced.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"bid_price1\":")
                    .Append((price - 0.5).ToString("F2", CultureInfo.InvariantCulture))
                    .Append(",\"ask_price1\":")
                    .Append((price + 0.5).ToString("F2", CultureInfo.InvariantCulture))
                    .Append("}}}}")
                    .ToString();
                var parseStart = Stopwatch.GetTimestamp();
                using (var document = JsonDocument.Parse(json))
                {
                    var root = document.RootElement;
                    var data = root.TryGetProperty("data", out var payload) ? payload : root;
                    var quotes = MarketStreamProtocol.ParseQuotes(data);
                    book.Apply(quotes);
                }
                durations.Add((Stopwatch.GetTimestamp() - parseStart) * 1_000_000.0 / Stopwatch.Frequency);
                produced++;
                nextAt += interval;
                if (nextAt < now - interval * 8) nextAt = now;
            }
            Thread.Sleep(0);
        }
        stopwatch.Stop();
        durations.Sort();
        var elapsed = Math.Max(0.001, stopwatch.Elapsed.TotalSeconds);
        var rate = produced / elapsed;
        var p99 = durations[(int)Math.Clamp(durations.Count * 0.99, 0, durations.Count - 1)];
        Assert.True(rate >= targetPerSecond * 0.9, $"achieved {rate:F0} diffs/s");
        Assert.True(p99 < 10_000, $"parse p99 {p99:F0} us");
        Assert.True(book.TryGet(symbols[0], out _));
    }
}
