using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SkiaSharp;
using TqSdk.Chart.Core;
using TqSdk.Chart.Skia;
using TqSdk.MarketData.Client;

var options = SoakOptions.Parse(args);
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.OutputJson))!);
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.OutputCsv))!);

var symbols = Enumerable.Range(0, options.Symbols)
    .Select(index => $"SHFE.rb{2701 + index}")
    .ToArray();
var prices = symbols.Select((_, index) => 3_000.0 + index * 25).ToArray();
var quotes = new QuoteBook();
var random = new Random(0x5A0A);
var bars = BuildInitialBars(symbols[0], prices[0]);
var scene = BuildScene(symbols[0], bars);
var renderer = new TqChartRenderer();
using var surface = SKSurface.Create(new SKImageInfo(options.Width, options.Height));
var frameTimes = new RingStats(600);
var sampleTimes = new RingStats(120);

var process = Process.GetCurrentProcess();
process.Refresh();
var startRss = process.WorkingSet64;
var startHandles = SafeHandleCount(process);
var startAllocated = GC.GetTotalAllocatedBytes(precise: false);
var baselineCaptured = false;
var measuredQuoteStart = 0L;
var measuredFrameStart = 0L;
var measuredSampleStart = 0L;
var stopwatch = Stopwatch.StartNew();
var nextQuoteAt = 0.0;
var nextFrameAt = 0.0;
var nextSampleAt = 0.0;
var nextCsvAt = 0.0;
var quoteCount = 0L;
var parsedQuoteCount = 0L;
var frameCount = 0L;
var sampleCount = 0L;
var maxRss = startRss;
var maxHandles = startHandles;
var quoteInterval = 1.0 / options.Rate;
var frameInterval = 1.0 / options.RenderFps;
var maxFrameMs = 0.0;
var parseTicks = 0L;
using var csv = new StreamWriter(options.OutputCsv, append: false, Encoding.UTF8);
csv.WriteLine("elapsed_sec,rss_mb,handles,gc_heap_mb,allocated_mb,quotes,parsed_quotes,samples,frames,p50_ms,p95_ms,p99_ms,parse_us");

Console.WriteLine(
    $"replay soak: {options.DurationSeconds}s duration + {options.WarmupSeconds}s warmup, "
    + $"{options.Rate:F0} quotes/s, {symbols.Length} symbols, {options.Width}x{options.Height}, "
    + $"render {options.RenderFps:F0}fps, sample 250ms");
Console.WriteLine($"json={options.OutputJson}");
Console.WriteLine($"csv={options.OutputCsv}");

var endAt = options.DurationSeconds + options.WarmupSeconds;
try
{
    while (stopwatch.Elapsed.TotalSeconds < endAt)
    {
        var now = stopwatch.Elapsed.TotalSeconds;
        if (!baselineCaptured && now >= options.WarmupSeconds)
        {
            process.Refresh();
            startRss = process.WorkingSet64;
            startHandles = SafeHandleCount(process);
            startAllocated = GC.GetTotalAllocatedBytes(precise: false);
            measuredQuoteStart = quoteCount;
            measuredFrameStart = frameCount;
            measuredSampleStart = sampleCount;
            frameTimes.Clear();
            sampleTimes.Clear();
            baselineCaptured = true;
        }
        while (now >= nextQuoteAt)
        {
            var symbolIndex = quoteCount % symbols.Length;
            var symbol = symbols[symbolIndex];
            prices[symbolIndex] = Math.Max(
                1,
                prices[symbolIndex] + random.Next(-2, 3) * 0.5);
            var price = prices[symbolIndex];
            var volume = quoteCount + 1;
            var json = new StringBuilder(160)
                .Append("{\"type\":\"diff\",\"data\":{\"quotes\":{\"")
                .Append(symbol)
                .Append("\":{\"last_price\":")
                .Append(price.ToString("F2", CultureInfo.InvariantCulture))
                .Append(",\"volume\":")
                .Append(volume.ToString(CultureInfo.InvariantCulture))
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
                var parsed = MarketStreamProtocol.ParseQuotes(data);
                quotes.Apply(parsed);
                parsedQuoteCount += parsed.Count;
            }
            parseTicks += Stopwatch.GetTimestamp() - parseStart;
            quoteCount++;
            nextQuoteAt += quoteInterval;
            if (nextQuoteAt < now - quoteInterval * 8)
            {
                nextQuoteAt = now;
            }
        }

        if (now >= nextSampleAt)
        {
            var sampleStart = Stopwatch.GetTimestamp();
            UpdateScene(ref scene, quotes, symbols[0], bars);
            sampleTimes.Add((Stopwatch.GetTimestamp() - sampleStart) * 1_000.0 / Stopwatch.Frequency);
            nextSampleAt += 0.25;
            sampleCount++;
        }

        if (now >= nextFrameAt)
        {
            var frameStart = Stopwatch.GetTimestamp();
            surface.Canvas.Clear(SKColors.Black);
            renderer.Render(
                surface.Canvas,
                options.Width,
                options.Height,
                scene,
                new ChartViewportSnapshot(Math.Max(0, scene.Bars.Count - 180), 180),
                default,
                ChartTheme.Dark);
            var frameMs = (Stopwatch.GetTimestamp() - frameStart) * 1_000.0 / Stopwatch.Frequency;
            frameTimes.Add(frameMs);
            maxFrameMs = Math.Max(maxFrameMs, frameMs);
            frameCount++;
            nextFrameAt += frameInterval;
            if (nextFrameAt < now - frameInterval * 4)
            {
                nextFrameAt = now;
            }
        }

        if (now >= nextCsvAt && now >= options.WarmupSeconds)
        {
            process.Refresh();
            var rss = process.WorkingSet64;
            var handles = SafeHandleCount(process);
            maxRss = Math.Max(maxRss, rss);
            maxHandles = Math.Max(maxHandles, handles);
            csv.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{now - options.WarmupSeconds:F1},{rss / 1024.0 / 1024.0:F1},{handles},"
                    + $"{GC.GetTotalMemory(false) / 1024.0 / 1024.0:F1},"
                    + $"{(GC.GetTotalAllocatedBytes(false) - startAllocated) / 1024.0 / 1024.0:F1},"
                    + $"{quoteCount},{parsedQuoteCount},{sampleCount},{frameCount},"
                    + $"{frameTimes.Percentile(50):F2},{frameTimes.Percentile(95):F2},"
                    + $"{frameTimes.Percentile(99):F2},"
                    + $"{(quoteCount == 0 ? 0 : parseTicks * 1_000_000.0 / Stopwatch.Frequency / quoteCount):F2}"));
            csv.Flush();
            Console.WriteLine(
                $"t={now:F0}s rss={rss / 1024.0 / 1024.0:F1}MB handles={handles} "
                + $"quotes={quoteCount} rate={quoteCount / Math.Max(1, now):F0}/s "
                + $"p95={frameTimes.Percentile(95):F2}ms p99={frameTimes.Percentile(99):F2}ms");
            nextCsvAt += options.ReportSeconds;
        }

        Thread.Sleep(1);
    }
}
finally
{
    stopwatch.Stop();
}

process.Refresh();
var endRss = process.WorkingSet64;
var endHandles = SafeHandleCount(process);
var measuredSeconds = Math.Max(1, stopwatch.Elapsed.TotalSeconds - options.WarmupSeconds);
var achievedRate = Math.Max(0, quoteCount - measuredQuoteStart) / measuredSeconds;
var rssGrowthPercent = startRss <= 0 ? 0 : (endRss - startRss) * 100.0 / startRss;
var handleGrowth = endHandles - startHandles;
var summary = new SoakSummary(
    Ok: achievedRate >= options.Rate * 0.95
        && frameTimes.Percentile(95) <= 16.7
        && frameTimes.Percentile(99) <= 33.0
        && rssGrowthPercent <= 30
        && handleGrowth <= 200
        && parsedQuoteCount >= quoteCount,
    DurationSeconds: options.DurationSeconds,
    WarmupSeconds: options.WarmupSeconds,
    TargetRate: options.Rate,
    AchievedRate: Math.Round(achievedRate, 1),
    Symbols: symbols.Length,
    Quotes: Math.Max(0, quoteCount - measuredQuoteStart),
    ParsedQuotes: Math.Max(0, parsedQuoteCount - measuredQuoteStart),
    Samples: Math.Max(0, sampleCount - measuredSampleStart),
    Frames: Math.Max(0, frameCount - measuredFrameStart),
    FrameP50Ms: Math.Round(frameTimes.Percentile(50), 3),
    FrameP95Ms: Math.Round(frameTimes.Percentile(95), 3),
    FrameP99Ms: Math.Round(frameTimes.Percentile(99), 3),
    MaxFrameMs: Math.Round(maxFrameMs, 3),
    SampleP95Ms: Math.Round(sampleTimes.Percentile(95), 3),
    RssStartMb: Math.Round(startRss / 1024.0 / 1024.0, 1),
    RssEndMb: Math.Round(endRss / 1024.0 / 1024.0, 1),
    MaxRssMb: Math.Round(maxRss / 1024.0 / 1024.0, 1),
    RssGrowthPercent: Math.Round(rssGrowthPercent, 2),
    HandlesStart: startHandles,
    HandlesEnd: endHandles,
    HandleGrowth: handleGrowth,
    AllocatedMb: Math.Round((GC.GetTotalAllocatedBytes(false) - startAllocated) / 1024.0 / 1024.0, 1),
    GcHeapMb: Math.Round(GC.GetTotalMemory(false) / 1024.0 / 1024.0, 1),
    AverageParseMicroseconds: quoteCount == 0
        ? 0
        : Math.Round(parseTicks * 1_000_000.0 / Stopwatch.Frequency / quoteCount, 3));

File.WriteAllText(
    options.OutputJson,
    JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"result={(summary.Ok ? "PASS" : "FAIL")} json={options.OutputJson} csv={options.OutputCsv}");
return summary.Ok ? 0 : 1;

static List<Bar> BuildInitialBars(string symbol, double price)
{
    _ = symbol;
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var start = now - 600 * 60_000L;
    var random = new Random(7);
    var bars = new List<Bar>(600);
    for (var index = 0; index < 600; index++)
    {
        var close = price + random.Next(-20, 21) * 0.5;
        var open = close + random.Next(-5, 6) * 0.5;
        bars.Add(new Bar(
            start + index * 60_000L,
            open,
            Math.Max(open, close) + random.Next(0, 4) * 0.5,
            Math.Min(open, close) - random.Next(0, 4) * 0.5,
            close,
            random.Next(10, 5_000)));
    }
    return bars;
}

static ChartScene BuildScene(string symbol, List<Bar> bars) => new()
{
    Symbol = symbol,
    PeriodLabel = "1m",
    PriceDecimals = 2,
    Bars = bars.ToArray(),
    Panes =
    [
        new ChartPane("main", "主图", ChartPaneKind.Main, 3),
        new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1),
        new ChartPane("rsi", "RSI", ChartPaneKind.Sub, 1),
        new ChartPane("macd", "MACD", ChartPaneKind.Sub, 1),
    ],
};

static void UpdateScene(
    ref ChartScene scene,
    QuoteBook quotes,
    string symbol,
    List<Bar> bars)
{
    if (!quotes.TryGet(symbol, out var snapshot) || snapshot?.LastPrice is not { } price)
    {
        return;
    }
    var last = bars[^1];
    bars[^1] = last with
    {
        Close = price,
        High = Math.Max(last.High, price),
        Low = Math.Min(last.Low, price),
        Volume = last.Volume + 1,
    };
    scene = new ChartScene
    {
        Symbol = scene.Symbol,
        PeriodLabel = scene.PeriodLabel,
        PriceDecimals = scene.PriceDecimals,
        Bars = bars.ToArray(),
        Panes = scene.Panes,
        Series = scene.Series,
        Drawings = scene.Drawings,
        Markers = scene.Markers,
    };
}

static int SafeHandleCount(Process value)
{
    try
    {
        return value.HandleCount;
    }
    catch
    {
        return 0;
    }
}

internal sealed record SoakSummary(
    bool Ok,
    int DurationSeconds,
    int WarmupSeconds,
    double TargetRate,
    double AchievedRate,
    int Symbols,
    long Quotes,
    long ParsedQuotes,
    long Samples,
    long Frames,
    double FrameP50Ms,
    double FrameP95Ms,
    double FrameP99Ms,
    double MaxFrameMs,
    double SampleP95Ms,
    double RssStartMb,
    double RssEndMb,
    double MaxRssMb,
    double RssGrowthPercent,
    int HandlesStart,
    int HandlesEnd,
    int HandleGrowth,
    double AllocatedMb,
    double GcHeapMb,
    double AverageParseMicroseconds);

internal sealed class RingStats(int capacity)
{
    private readonly double[] _values = new double[capacity];
    private int _index;
    private int _count;

    public void Add(double value)
    {
        _values[_index] = value;
        _index = (_index + 1) % _values.Length;
        if (_count < _values.Length) _count++;
    }

    public void Clear()
    {
        _index = 0;
        _count = 0;
    }

    public double Percentile(double percentile)
    {
        if (_count == 0) return 0;
        var copy = new double[_count];
        Array.Copy(_values, copy, _count);
        Array.Sort(copy);
        var index = (int)Math.Clamp(
            Math.Ceiling(percentile / 100.0 * copy.Length) - 1,
            0,
            copy.Length - 1);
        return copy[index];
    }
}

internal sealed record SoakOptions(
    int DurationSeconds,
    int WarmupSeconds,
    double Rate,
    int Symbols,
    int Width,
    int Height,
    double RenderFps,
    double ReportSeconds,
    string OutputJson,
    string OutputCsv)
{
    public static SoakOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal)
                || index + 1 >= args.Length)
            {
                continue;
            }
            values[args[index][2..]] = args[++index];
        }
        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return new SoakOptions(
            GetInt("seconds", 300),
            GetInt("warmup", 5),
            GetDouble("rate", 1_000),
            GetInt("symbols", 20),
            GetInt("width", 1_600),
            GetInt("height", 900),
            GetDouble("fps", 60),
            GetDouble("report-seconds", 10),
            Get("json", Path.Combine("artifacts", $"native-replay-{stamp}.json")),
            Get("csv", Path.Combine("artifacts", $"native-replay-{stamp}.csv")));

        int GetInt(string key, int fallback) =>
            values.TryGetValue(key, out var raw) && int.TryParse(raw, out var parsed)
                ? parsed
                : fallback;

        double GetDouble(string key, double fallback) =>
            values.TryGetValue(key, out var raw)
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;

        string Get(string key, string fallback) =>
            values.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
                ? raw
                : fallback;
    }
}
