using SkiaSharp;
using TqSdk.Chart.Core;
using TqSdk.Chart.Skia;
using Xunit.Abstractions;

namespace TqSdk.Chart.Skia.Tests;

public sealed class ChartRendererTests(ITestOutputHelper output)
{
    [Fact]
    public void RendersTwentyThousandBarsAcrossFourPanes()
    {
        var scene = BuildScene(20_000);
        var viewport = new ChartViewportSnapshot(scene.Bars.Count - 180, 180);
        var renderer = new TqChartRenderer();
        using var surface = SKSurface.Create(new SKImageInfo(1_600, 900));
        ChartRenderMetrics? last = null;
        for (var frame = 0; frame < 4; frame++)
        {
            surface.Canvas.Clear(SKColors.Black);
            last = renderer.Render(
                surface.Canvas,
                1_600,
                900,
                scene,
                viewport,
                new ChartCrosshairSnapshot(true, scene.Bars.Count - 20, 3_800, 800, 420),
                ChartTheme.Dark);
            output.WriteLine(
                $"frame {frame}: {last.Value.FrameMilliseconds:F2} ms, "
                + $"{last.Value.VisibleBars} visible bars, {last.Value.PaneCount} panes");
        }

        Assert.NotNull(last);
        Assert.Equal(4, last.Value.PaneCount);
        Assert.Equal(180, last.Value.VisibleBars);
        Assert.True(last.Value.FrameMilliseconds < 100, $"render took {last.Value.FrameMilliseconds:F2} ms");

        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 90);
        Assert.NotNull(png);
        Assert.True(png.Size > 10_000);
        var path = Path.Combine(Path.GetTempPath(), "tqsdk-native-chart-poc.png");
        using (var stream = File.Create(path))
        {
            png.SaveTo(stream);
        }
        output.WriteLine($"snapshot: {path} ({png.Size:N0} bytes)");
    }

    [Fact]
    public void RendersTwoThousandVisibleBarsWithinFrameBudget()
    {
        var scene = BuildScene(20_000);
        var viewport = new ChartViewportSnapshot(scene.Bars.Count - 2_000, 2_000);
        var renderer = new TqChartRenderer();
        using var surface = SKSurface.Create(new SKImageInfo(1_600, 900));
        ChartRenderMetrics? last = null;
        for (var frame = 0; frame < 3; frame++)
        {
            last = renderer.Render(
                surface.Canvas,
                1_600,
                900,
                scene,
                viewport,
                default,
                ChartTheme.Dark);
            output.WriteLine($"2000-bar frame {frame}: {last.Value.FrameMilliseconds:F2} ms");
        }

        Assert.NotNull(last);
        Assert.Equal(2_000, last.Value.VisibleBars);
        Assert.True(last.Value.FrameMilliseconds < 16, $"render took {last.Value.FrameMilliseconds:F2} ms");
    }

    [Fact]
    public void RendersEmptySceneWithoutThrowing()
    {
        var renderer = new TqChartRenderer();
        using var surface = SKSurface.Create(new SKImageInfo(800, 500));
        var metrics = renderer.Render(
            surface.Canvas,
            800,
            500,
            new ChartScene(),
            new ChartViewportSnapshot(0, 100),
            default,
            ChartTheme.Dark);
        Assert.Equal(0, metrics.TotalBars);
    }

    private static ChartScene BuildScene(int count)
    {
        var bars = new Bar[count];
        var closes = new double[count];
        var random = new Random(42);
        var start = DateTimeOffset.UtcNow.AddMinutes(-count).ToUnixTimeMilliseconds();
        var price = 3_800d;
        for (var i = 0; i < count; i++)
        {
            var open = price;
            price = Math.Max(10, open + Math.Sin(i / 800d) * 0.4 + (random.NextDouble() - 0.5) * 2);
            var high = Math.Max(open, price) + random.NextDouble();
            var low = Math.Min(open, price) - random.NextDouble();
            bars[i] = new Bar(start + i * 60_000L, open, high, low, price, 100 + random.NextInt64(0, 8_000));
            closes[i] = price;
        }

        return new ChartScene
        {
            Symbol = "BENCH.rb",
            PeriodLabel = "1m",
            PriceDecimals = 1,
            Bars = bars,
            Panes =
            [
                new ChartPane("main", "主图", ChartPaneKind.Main, 4.2),
                new ChartPane("volume", "成交量", ChartPaneKind.Volume, 1.1),
                new ChartPane("trend", "趋势", ChartPaneKind.Sub, 1.25),
                new ChartPane("osc", "震荡", ChartPaneKind.Sub, 1.25),
            ],
            Series =
            [
                new ChartSeries("fast", "trend", "FAST", ChartSeriesKind.Line, MovingAverage(closes, 20), ChartColor.FromHex("#f0b90b")),
                new ChartSeries("slow", "trend", "SLOW", ChartSeriesKind.Line, MovingAverage(closes, 60), ChartColor.FromHex("#53b7ff")),
                new ChartSeries("osc", "osc", "OSC", ChartSeriesKind.Line, Difference(closes, 20, 60), ChartColor.FromHex("#a78bfa")),
            ],
        };
    }

    private static double[] MovingAverage(double[] closes, int period)
    {
        var result = new double[closes.Length];
        Array.Fill(result, double.NaN);
        var sum = 0d;
        for (var i = 0; i < closes.Length; i++)
        {
            sum += closes[i];
            if (i >= period) sum -= closes[i - period];
            if (i >= period - 1) result[i] = sum / period;
        }
        return result;
    }

    private static double[] Difference(double[] closes, int fast, int slow)
    {
        var fastValues = MovingAverage(closes, fast);
        var slowValues = MovingAverage(closes, slow);
        return fastValues.Zip(slowValues, (a, b) => a - b).ToArray();
    }
}
