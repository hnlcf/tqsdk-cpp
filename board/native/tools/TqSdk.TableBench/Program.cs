using System.Diagnostics;
using System.Globalization;
using System.Text;
using TqSdk.Table;

var rows = ReadInt("--rows", 10_000, 10, 200_000);
var frames = ReadInt("--frames", 600, 10, 100_000);
var window = ReadInt("--window", 100, 10, 1_000);
var jsonPath = ReadString("--json");
var csvPath = ReadString("--csv");
var seed = ReadInt("--seed", 42, 0, int.MaxValue);

var data = BuildRows(rows, seed);
var sortState = new TableSortState();
sortState.Toggle("pnl");
var stopwatch = Stopwatch.StartNew();
var sorted = sortState.Apply(data, (row, key) => key switch
{
    "pnl" => row.Pnl,
    "volume" => row.Volume,
    "symbol" => row.Symbol,
    "time" => row.TimeMs,
    _ => null,
});
var sortMilliseconds = stopwatch.Elapsed.TotalMilliseconds;

var frameTimes = new List<double>(frames);
var windowRows = new BenchRow[window];
var checksum = 0d;
var offset = 0;
var maxOffset = Math.Max(1, sorted.Count - window);
for (var frame = 0; frame < Math.Min(10, frames); frame++)
{
    offset = (offset + 7) % maxOffset;
    Array.Copy(sorted.ToArray(), offset, windowRows, 0, window);
}
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
var workingSetBefore = Process.GetCurrentProcess().WorkingSet64;
var scroll = Stopwatch.StartNew();
var sortedArray = sorted.ToArray();
for (var frame = 0; frame < frames; frame++)
{
    var stamp = Stopwatch.GetTimestamp();
    offset = (offset + 7) % maxOffset;
    Array.Copy(sortedArray, offset, windowRows, 0, window);
    var visibleSum = 0d;
    foreach (var row in windowRows) visibleSum += row.Pnl + row.Volume;
    checksum += visibleSum;
    frameTimes.Add(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
}
scroll.Stop();

var exportStopwatch = Stopwatch.StartNew();
var headers = new[] { "time", "symbol", "volume", "pnl", "status" };
var csv = TableExport.BuildCsv(
    headers,
    sortedArray.Select(row => new[]
    {
        row.TimeMs.ToString(CultureInfo.InvariantCulture),
        row.Symbol,
        row.Volume.ToString(CultureInfo.InvariantCulture),
        row.Pnl.ToString("F2", CultureInfo.InvariantCulture),
        row.Status,
    }));
exportStopwatch.Stop();
var allocatedAfter = GC.GetTotalAllocatedBytes(precise: true);
var workingSetAfter = Process.GetCurrentProcess().WorkingSet64;
var sortedFrames = frameTimes.OrderBy(value => value).ToArray();
double Percentile(double percentile) =>
    sortedFrames.Length == 0
        ? 0
        : sortedFrames[Math.Clamp((int)Math.Ceiling(percentile * sortedFrames.Length) - 1, 0, sortedFrames.Length - 1)];
var p50 = Percentile(0.50);
var p95 = Percentile(0.95);
var p99 = Percentile(0.99);
var max = sortedFrames.Length == 0 ? 0 : sortedFrames[^1];
var ok = rows == 10_000
         && frames >= 600
         && p95 <= 16
         && csv.Length > 100_000;

var report = new StringBuilder();
report.AppendLine("{");
report.Append("  \"ok\": ").Append(ok ? "true" : "false").AppendLine(",");
report.Append("  \"rows\": ").Append(rows).AppendLine(",");
report.Append("  \"frames\": ").Append(frames).AppendLine(",");
report.Append("  \"window\": ").Append(window).AppendLine(",");
report.Append("  \"sort_ms\": ").Append(Format(sortMilliseconds)).AppendLine(",");
report.Append("  \"scroll_ms\": ").Append(Format(scroll.Elapsed.TotalMilliseconds)).AppendLine(",");
report.Append("  \"frame_p50_ms\": ").Append(Format(p50)).AppendLine(",");
report.Append("  \"frame_p95_ms\": ").Append(Format(p95)).AppendLine(",");
report.Append("  \"frame_p99_ms\": ").Append(Format(p99)).AppendLine(",");
report.Append("  \"frame_max_ms\": ").Append(Format(max)).AppendLine(",");
report.Append("  \"export_ms\": ").Append(Format(exportStopwatch.Elapsed.TotalMilliseconds)).AppendLine(",");
report.Append("  \"csv_bytes\": ").Append(csv.Length).AppendLine(",");
report.Append("  \"allocated_mb\": ").Append(Format((allocatedAfter - allocatedBefore) / 1024.0 / 1024.0)).AppendLine(",");
report.Append("  \"working_set_before_mb\": ").Append(Format(workingSetBefore / 1024.0 / 1024.0)).AppendLine(",");
report.Append("  \"working_set_after_mb\": ").Append(Format(workingSetAfter / 1024.0 / 1024.0)).AppendLine(",");
report.Append("  \"checksum\": ").Append(Format(checksum)).AppendLine();
report.AppendLine("}");
Console.WriteLine(report.ToString());
if (jsonPath is not null)
{
    var directory = Path.GetDirectoryName(jsonPath);
    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    File.WriteAllText(jsonPath, report.ToString());
}
if (csvPath is not null)
{
    var directory = Path.GetDirectoryName(csvPath);
    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    var csvBuilder = new StringBuilder("frame,milliseconds\n");
    for (var index = 0; index < frameTimes.Count; index++)
    {
        csvBuilder.Append(index).Append(',').Append(Format(frameTimes[index])).Append('\n');
    }
    File.WriteAllText(csvPath, csvBuilder.ToString());
}
return ok ? 0 : 1;

string? ReadString(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

int ReadInt(string name, int fallback, int min, int max)
{
    var text = ReadString(name);
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        ? Math.Clamp(value, min, max)
        : fallback;
}

static string Format(double value) =>
    value.ToString("0.###", CultureInfo.InvariantCulture);

static List<BenchRow> BuildRows(int count, int seed)
{
    var random = new Random(seed);
    var rows = new List<BenchRow>(count);
    var start = DateTimeOffset.UtcNow.AddSeconds(-count).ToUnixTimeMilliseconds();
    for (var index = 0; index < count; index++)
    {
        rows.Add(new BenchRow(
            start + index * 1000L,
            $"KQ.m@SHFE.{index % 50}",
            random.NextInt64(1, 100_000),
            Math.Round((random.NextDouble() - 0.5) * 20_000, 2),
            index % 17 == 0 ? "已撤" : "全部成交"));
    }
    return rows;
}

internal sealed record BenchRow(long TimeMs, string Symbol, long Volume, double Pnl, string Status);
