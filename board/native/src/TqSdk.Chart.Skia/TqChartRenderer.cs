using System.Diagnostics;
using System.Globalization;
using System.Text;
using SkiaSharp;
using TqSdk.Chart.Core;
using TqSdk.Ui;

namespace TqSdk.Chart.Skia;

public sealed class TqChartRenderer
{
    private static readonly SKTypeface LatinTypeface =
        SKFontManager.Default.MatchFamily("Roboto") ?? SKTypeface.Default;
    private static readonly SKTypeface CjkTypeface =
        SKFontManager.Default.MatchCharacter('中') ?? LatinTypeface;

    private readonly object _staticCacheGate = new();
    private readonly Dictionary<string, SKPicture> _staticCache = new(StringComparer.Ordinal);
    private readonly Queue<string> _staticCacheOrder = new();
    private long _staticLayerHits;
    private long _staticLayerMisses;

    /// <summary>静态图层（网格/坐标轴/标题）缓存命中次数，供性能测试与诊断读取。</summary>
    public long StaticLayerHits => Interlocked.Read(ref _staticLayerHits);
    public long StaticLayerMisses => Interlocked.Read(ref _staticLayerMisses);

    /// <summary>释放所有缓存的 SKPicture；尺寸/主题大量变化时可显式调用。</summary>
    public void ClearStaticCache()
    {
        lock (_staticCacheGate)
        {
            foreach (var picture in _staticCache.Values) picture.Dispose();
            _staticCache.Clear();
            _staticCacheOrder.Clear();
        }
    }

    public ChartRenderMetrics Render(
        SKCanvas canvas,
        double width,
        double height,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartCrosshairSnapshot crosshair,
        ChartTheme theme,
        IReadOnlyDictionary<string, PriceRange>? priceOverrides = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var layout = ChartLayoutEngine.Compute(width, height, scene.Panes);
        var staticKey = BuildStaticKey(width, height, scene, viewport, theme, priceOverrides);
        canvas.DrawPicture(GetStaticPicture(staticKey, width, height, scene, viewport, theme, priceOverrides));

        using var labelFont = new SKFont(LatinTypeface, (float)UiTokens.Fonts.Caption, 1, 0);
        foreach (var pane in layout.Panes)
        {
            var range = RangeFor(scene, viewport, pane, priceOverrides);
            var scale = new PriceScale(pane.Plot, range);
            var (start, end) = viewport.VisibleRange(scene.Bars.Count, 0);

            canvas.Save();
            canvas.ClipRect(ToRect(pane.Plot));
            if (pane.Pane.Kind == ChartPaneKind.Main && !scene.IsIntraday)
            {
                DrawCandles(canvas, scene, viewport, pane.Plot, scale, theme, start, end);
            }
            if (pane.Pane.Kind == ChartPaneKind.Volume)
            {
                DrawVolume(canvas, scene, viewport, pane.Plot, scale, theme, start, end);
            }
            foreach (var series in scene.Series.Where(item => item.PaneId == pane.Pane.Id))
            {
                DrawSeries(canvas, scene, viewport, pane.Plot, scale, series, start, end);
            }
            if (pane.Pane.Kind == ChartPaneKind.Main && scene.Markers.Count > 0)
            {
                DrawMarkers(canvas, scene, viewport, pane.Plot, scale, theme, labelFont);
            }
            DrawDrawings(canvas, scene, viewport, pane, scale, theme, labelFont);
            canvas.Restore();
        }

        DrawLatestPriceTags(canvas, scene, viewport, layout, theme, labelFont, priceOverrides);
        DrawCrosshair(canvas, scene, viewport, layout, crosshair, theme, labelFont);

        stopwatch.Stop();
        var (visibleStart, visibleEnd) = viewport.VisibleRange(scene.Bars.Count, 0);
        return new ChartRenderMetrics(
            stopwatch.Elapsed.TotalMilliseconds,
            scene.Bars.Count,
            Math.Max(0, visibleEnd - visibleStart),
            scene.Panes.Count);
    }

    private SKPicture GetStaticPicture(
        string key,
        double width,
        double height,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartTheme theme,
        IReadOnlyDictionary<string, PriceRange>? priceOverrides)
    {
        lock (_staticCacheGate)
        {
            if (_staticCache.TryGetValue(key, out var cached))
            {
                Interlocked.Increment(ref _staticLayerHits);
                return cached;
            }
            Interlocked.Increment(ref _staticLayerMisses);
            var picture = RecordStaticLayer(width, height, scene, viewport, theme, priceOverrides);
            if (_staticCache.Count >= 4)
            {
                var oldest = _staticCacheOrder.Dequeue();
                if (_staticCache.Remove(oldest, out var oldPicture)) oldPicture.Dispose();
            }
            _staticCache[key] = picture;
            _staticCacheOrder.Enqueue(key);
            return picture;
        }
    }

    private static SKPicture RecordStaticLayer(
        double width,
        double height,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartTheme theme,
        IReadOnlyDictionary<string, PriceRange>? priceOverrides)
    {
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0, 0, (float)width, (float)height));
        var layout = ChartLayoutEngine.Compute(width, height, scene.Panes);
        canvas.Clear(ToColor(theme.Background));
        using var gridPaint = Paint(theme.Grid, strokeWidth: 1);
        using var borderPaint = Paint(theme.Border, strokeWidth: 1);
        using var mutedPaint = Paint(theme.Muted, strokeWidth: 1);
        using var textPaint = TextPaint(theme.Text);
        using var mutedTextPaint = TextPaint(theme.Muted);
        using var labelFont = new SKFont(LatinTypeface, (float)UiTokens.Fonts.Caption, 1, 0);
        using var titleFont = new SKFont(LatinTypeface, (float)UiTokens.Fonts.Subtitle, 1, 0);

        DrawTimeGridAndVerticalLines(canvas, scene, viewport, layout, gridPaint);
        foreach (var pane in layout.Panes)
        {
            var range = RangeFor(scene, viewport, pane, priceOverrides);
            var scale = new PriceScale(pane.Plot, range);
            DrawPaneGrid(canvas, pane, scale, scene, theme, gridPaint, mutedTextPaint, labelFont);
            DrawPaneTitle(canvas, pane, scene, theme, titleFont, textPaint);
            if (pane.Plot.Y > layout.PlotArea.Y + 0.5)
            {
                canvas.DrawLine(
                    (float)pane.Plot.X,
                    (float)(pane.Plot.Y - ChartLayoutEngine.PaneGap / 2),
                    (float)pane.Plot.Right,
                    (float)(pane.Plot.Y - ChartLayoutEngine.PaneGap / 2),
                    borderPaint);
            }
        }
        DrawTimeAxis(canvas, scene, viewport, layout, mutedPaint, mutedTextPaint, labelFont);
        return recorder.EndRecording();
    }

    private static string BuildStaticKey(
        double width,
        double height,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartTheme theme,
        IReadOnlyDictionary<string, PriceRange>? priceOverrides)
    {
        var key = new StringBuilder(384);
        key.Append(width.ToString("F1", CultureInfo.InvariantCulture)).Append('x')
            .Append(height.ToString("F1", CultureInfo.InvariantCulture)).Append('|')
            .Append(scene.Symbol).Append('|').Append(scene.PeriodLabel).Append('|')
            .Append(scene.PriceDecimals).Append(scene.IsIntraday ? "|I" : "|C").Append('|')
            .Append(scene.Bars.Count).Append('|')
            .Append(viewport.StartIndex.ToString("F3", CultureInfo.InvariantCulture)).Append('|')
            .Append(viewport.VisibleCount.ToString("F3", CultureInfo.InvariantCulture)).Append('|');
        AppendTheme(key, theme);
        foreach (var pane in scene.Panes)
        {
            key.Append(pane.Id).Append(',').Append(pane.Kind).Append(',')
                .Append(pane.Weight.ToString("F2", CultureInfo.InvariantCulture)).Append(';');
        }
        foreach (var series in scene.Series)
        {
            key.Append(series.Id).Append(',').Append(series.PaneId).Append(',')
                .Append(series.Values.Length).Append(';');
        }
        if (priceOverrides is not null)
        {
            foreach (var (pane, range) in priceOverrides.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                key.Append(pane).Append(':')
                    .Append(range.Min.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                    .Append(range.Max.ToString("F4", CultureInfo.InvariantCulture)).Append(';');
            }
        }

        var (start, end) = viewport.VisibleRange(scene.Bars.Count, 0);
        start = Math.Clamp(start, 0, scene.Bars.Count);
        end = Math.Clamp(end, start, scene.Bars.Count);
        double min = double.PositiveInfinity, max = double.NegativeInfinity, maxVolume = 0;
        for (var index = start; index < end; index++)
        {
            var bar = scene.Bars[index];
            if (!bar.IsValid) continue;
            min = Math.Min(min, bar.Low);
            max = Math.Max(max, bar.High);
            maxVolume = Math.Max(maxVolume, bar.Volume);
        }
        if (double.IsFinite(min))
        {
            key.Append(min.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                .Append(max.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                .Append(maxVolume.ToString("F4", CultureInfo.InvariantCulture)).Append('|');
        }
        if (end > start)
        {
            key.Append(scene.Bars[start].TimeMs).Append(',')
                .Append(scene.Bars[end - 1].TimeMs).Append('|');
        }
        foreach (var series in scene.Series)
        {
            double seriesMin = double.PositiveInfinity, seriesMax = double.NegativeInfinity;
            var count = Math.Min(series.Values.Length, end);
            for (var index = start; index < count; index++)
            {
                var value = series.Values[index];
                if (!double.IsFinite(value)) continue;
                seriesMin = Math.Min(seriesMin, value);
                seriesMax = Math.Max(seriesMax, value);
            }
            if (double.IsFinite(seriesMin))
            {
                key.Append(series.Id).Append(':')
                    .Append(seriesMin.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                    .Append(seriesMax.ToString("F4", CultureInfo.InvariantCulture)).Append(';');
            }
        }
        return key.ToString();
    }

    private static void AppendTheme(StringBuilder builder, ChartTheme theme)
    {
        foreach (var color in new[]
                 {
                     theme.Background, theme.Panel, theme.Grid, theme.Border, theme.Text,
                     theme.Muted, theme.Up, theme.Down, theme.Crosshair, theme.CrosshairLabel,
                     theme.Accent, theme.LastPriceLine,
                 })
        {
            builder.Append(color.ToArgb().ToString("X8", CultureInfo.InvariantCulture));
        }
        builder.Append('|');
    }

    private static void DrawTimeGridAndVerticalLines(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartLayoutResult layout,
        SKPaint gridPaint)
    {
        if (scene.Bars.Count == 0) return;
        foreach (var tick in TickMath.BarTicks(scene.Bars, viewport, 7))
        {
            var x = (float)viewport.IndexToX(tick.Index, layout.PlotArea.X, layout.PlotArea.Width);
            canvas.DrawLine(
                x,
                (float)layout.PlotArea.Y,
                x,
                (float)(layout.PlotArea.Bottom),
                gridPaint);
        }
    }

    private static void DrawPaneGrid(
        SKCanvas canvas,
        PaneLayout pane,
        PriceScale scale,
        ChartScene scene,
        ChartTheme theme,
        SKPaint gridPaint,
        SKPaint textPaint,
        SKFont font)
    {
        var ticks = TickMath.NiceTicks(scale.Range.Min, scale.Range.Max, pane.Pane.Kind == ChartPaneKind.Main ? 5 : 3);
        foreach (var tick in ticks)
        {
            var y = (float)scale.PriceToY(tick);
            canvas.DrawLine(
                (float)pane.Plot.X,
                y,
                (float)pane.Plot.Right,
                y,
                gridPaint);
            canvas.DrawLine(
                (float)pane.Plot.Right,
                y,
                (float)pane.Plot.Right + 3,
                y,
                gridPaint);
            var label = pane.Pane.Kind == ChartPaneKind.Volume
                ? FormatCompact(tick)
                : tick.ToString($"F{scene.PriceDecimals}");
            DrawText(
                canvas,
                label,
                (float)(pane.PriceAxis.Right - 4),
                y + 3.5f,
                SKTextAlign.Right,
                font,
                textPaint);
        }
        canvas.DrawLine(
            (float)pane.Plot.Right,
            (float)pane.Plot.Y,
            (float)pane.Plot.Right,
            (float)pane.Plot.Bottom,
            gridPaint);
    }

    private static void DrawCandles(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartRect plot,
        PriceScale scale,
        ChartTheme theme,
        int start,
        int end)
    {
        if (scene.Bars.Count == 0) return;
        var barWidth = plot.Width / Math.Max(1, viewport.VisibleCount);
        var bodyWidth = Math.Max(1, barWidth * 0.64);
        using var wickPaint = new SKPaint { IsAntialias = true, StrokeWidth = 1, Style = SKPaintStyle.Stroke };
        using var bodyPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        for (var index = start; index < end; index++)
        {
            var bar = scene.Bars[index];
            if (!bar.IsValid) continue;
            var x = (float)viewport.IndexToX(index, plot.X, plot.Width);
            if (x < plot.X - barWidth || x > plot.Right + barWidth) continue;
            var isUp = bar.Close >= bar.Open;
            var color = isUp ? theme.Up : theme.Down;
            wickPaint.Color = ToColor(color);
            bodyPaint.Color = ToColor(color);
            bodyPaint.Style = isUp ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
            bodyPaint.StrokeWidth = 1;
            var high = (float)scale.PriceToY(bar.High);
            var low = (float)scale.PriceToY(bar.Low);
            var open = (float)scale.PriceToY(bar.Open);
            var close = (float)scale.PriceToY(bar.Close);
            var top = Math.Min(open, close);
            var bottom = Math.Max(open, close);
            if (bottom - top < 1) bottom = top + 1;
            // 上涨为空心 K：影线只画实体上下两端，不穿过蜡烛实体。
            if (isUp)
            {
                canvas.DrawLine(x, high, x, top, wickPaint);
                canvas.DrawLine(x, bottom, x, low, wickPaint);
            }
            else
            {
                canvas.DrawLine(x, high, x, low, wickPaint);
            }
            canvas.DrawRect(
                new SKRect(x - (float)bodyWidth / 2, top, x + (float)bodyWidth / 2, bottom),
                bodyPaint);
        }
    }

    private static void DrawVolume(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartRect plot,
        PriceScale scale,
        ChartTheme theme,
        int start,
        int end)
    {
        var barWidth = plot.Width / Math.Max(1, viewport.VisibleCount);
        var bodyWidth = Math.Max(1, barWidth * 0.64);
        var baseline = (float)scale.PriceToY(0);
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        for (var index = start; index < end; index++)
        {
            var bar = scene.Bars[index];
            var x = (float)viewport.IndexToX(index, plot.X, plot.Width);
            if (x < plot.X - barWidth || x > plot.Right + barWidth) continue;
            paint.Color = ToColor(bar.Close >= bar.Open ? theme.Up : theme.Down);
            var y = (float)scale.PriceToY(bar.Volume);
            var top = Math.Min(y, baseline);
            var bottom = Math.Max(y, baseline);
            if (bottom - top < 1) bottom = top + 1;
            canvas.DrawRect(
                new SKRect(x - (float)bodyWidth / 2, top, x + (float)bodyWidth / 2, bottom),
                paint);
        }
    }

    private static void DrawSeries(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartRect plot,
        PriceScale scale,
        ChartSeries series,
        int start,
        int end)
    {
        if (series.Kind == ChartSeriesKind.Histogram)
        {
            var baseline = (float)scale.PriceToY(0);
            var barWidth = plot.Width / Math.Max(1, viewport.VisibleCount);
            var bodyWidth = Math.Max(1, barWidth * 0.64);
            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = ToColor(series.Color) };
            for (var index = start; index < end && index < series.Values.Length; index++)
            {
                var value = series.Values[index];
                if (!double.IsFinite(value)) continue;
                var x = (float)viewport.IndexToX(index, plot.X, plot.Width);
                var y = (float)scale.PriceToY(value);
                var top = Math.Min(y, baseline);
                var bottom = Math.Max(y, baseline);
                if (bottom - top < 1) bottom = top + 1;
                canvas.DrawRect(
                    new SKRect(x - (float)bodyWidth / 2, top, x + (float)bodyWidth / 2, bottom),
                    fill);
            }
            return;
        }

        using var path = new SKPath();
        using var lineEffect = CreateLineEffect(series.LineStyle);
        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)Math.Max(0.75, series.LineWidth),
            Color = ToColor(series.Color),
            PathEffect = lineEffect,
        };
        var hasPoint = false;
        var previousIndex = int.MinValue;
        for (var index = start; index < end && index < series.Values.Length; index++)
        {
            var value = series.Values[index];
            if (!double.IsFinite(value))
            {
                hasPoint = false;
                continue;
            }
            var x = (float)viewport.IndexToX(index, plot.X, plot.Width);
            var y = (float)scale.PriceToY(value);
            if (!hasPoint || index != previousIndex + 1)
            {
                path.MoveTo(x, y);
            }
            else
            {
                path.LineTo(x, y);
            }
            hasPoint = true;
            previousIndex = index;
        }
        canvas.DrawPath(path, stroke);
    }

    private static SKPathEffect? CreateLineEffect(ChartLineStyle style) =>
        style switch
        {
            ChartLineStyle.Dashed => SKPathEffect.CreateDash([6f, 4f], 0f),
            ChartLineStyle.Dotted => SKPathEffect.CreateDash([1.5f, 3f], 0f),
            _ => null,
        };

    private static void DrawMarkers(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartRect plot,
        PriceScale scale,
        ChartTheme theme,
        SKFont font)
    {
        using var textPaint = TextPaint(theme.Text);
        foreach (var marker in scene.Markers)
        {
            if (marker.BarIndex < 0 || marker.BarIndex >= scene.Bars.Count) continue;
            var x = (float)viewport.IndexToX(marker.BarIndex, plot.X, plot.Width);
            if (x < plot.X - 8 || x > plot.Right + 8) continue;
            var y = (float)scale.PriceToY(marker.Price);
            var buy = marker.Kind == ChartMarkerKind.Buy;
            var color = buy ? theme.Up : theme.Down;
            using var fill = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = ToColor(color),
            };
            var offset = buy ? 1f : -1f;
            var tipY = y + offset * 8;
            var baseY = y + offset * 18;
            using var path = new SKPath();
            path.MoveTo(x, tipY);
            path.LineTo(x - 5, baseY);
            path.LineTo(x + 5, baseY);
            path.Close();
            canvas.DrawPath(path, fill);
            if (!string.IsNullOrWhiteSpace(marker.Text))
            {
                DrawText(
                    canvas,
                    marker.Text!,
                    x + (buy ? 8 : -8),
                    baseY + (buy ? 12 : 12),
                    buy ? SKTextAlign.Left : SKTextAlign.Right,
                    font,
                    textPaint);
            }
        }
    }

    private static void DrawDrawings(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        PaneLayout pane,
        PriceScale scale,
        ChartTheme theme,
        SKFont font)
    {
        foreach (var drawing in scene.Drawings.Where(item => item.PaneId == pane.Pane.Id))
        {
            var color = drawing.Color ?? theme.Accent;
            using var paint = Paint(color, (float)Math.Max(1, drawing.LineWidth));
            using var textPaint = TextPaint(theme.Text);
            switch (drawing.Kind)
            {
                case ChartDrawingKind.HorizontalLine:
                    {
                        var y = (float)scale.PriceToY(drawing.StartPrice);
                        canvas.DrawLine(
                            (float)pane.Plot.X, y, (float)pane.Plot.Right, y, paint);
                        if (!string.IsNullOrWhiteSpace(drawing.Text))
                        {
                            DrawText(
                                canvas,
                                drawing.Text,
                                (float)pane.Plot.X + 5,
                                y - 4,
                                SKTextAlign.Left,
                                font,
                                textPaint);
                        }
                        break;
                    }
                case ChartDrawingKind.TrendLine:
                    {
                        var x1 = (float)viewport.IndexToX(
                            drawing.StartIndex, pane.Plot.X, pane.Plot.Width);
                        var y1 = (float)scale.PriceToY(drawing.StartPrice);
                        var x2 = (float)viewport.IndexToX(
                            drawing.EndIndex, pane.Plot.X, pane.Plot.Width);
                        var y2 = (float)scale.PriceToY(drawing.EndPrice);
                        canvas.DrawLine(x1, y1, x2, y2, paint);
                        break;
                    }
                case ChartDrawingKind.Fibonacci:
                    {
                        ReadOnlySpan<double> levels =
                            [0.0, 0.236, 0.382, 0.5, 0.618, 0.786, 1.0];
                        var delta = drawing.EndPrice - drawing.StartPrice;
                        for (var index = 0; index < levels.Length; index++)
                        {
                            var level = levels[index];
                            var price = drawing.StartPrice + delta * level;
                            var y = (float)scale.PriceToY(price);
                            using var fibPaint = Paint(color, (float)Math.Max(1, drawing.LineWidth * 0.8));
                            using var effect = SKPathEffect.CreateDash(
                                index == 0 || index == levels.Length - 1
                                    ? [2f, 2f]
                                    : [4f, 3f],
                                0f);
                            fibPaint.PathEffect = effect;
                            canvas.DrawLine((float)pane.Plot.X, y, (float)pane.Plot.Right, y, fibPaint);
                            var label = $"{level * 100:0.0}% "
                                + price.ToString($"F{scene.PriceDecimals}", CultureInfo.InvariantCulture);
                            DrawText(
                                canvas,
                                label,
                                (float)pane.Plot.X + 5,
                                y - 3,
                                SKTextAlign.Left,
                                font,
                                textPaint);
                        }
                        break;
                    }
                case ChartDrawingKind.Text:
                    {
                        if (string.IsNullOrWhiteSpace(drawing.Text)) break;
                        var x = (float)viewport.IndexToX(
                            drawing.StartIndex, pane.Plot.X, pane.Plot.Width);
                        var y = (float)scale.PriceToY(drawing.StartPrice);
                        DrawText(canvas, drawing.Text, x + 4, y - 4, SKTextAlign.Left, font, textPaint);
                        break;
                    }
            }
        }
    }

    private static void DrawPaneTitle(
        SKCanvas canvas,
        PaneLayout pane,
        ChartScene scene,
        ChartTheme theme,
        SKFont font,
        SKPaint textPaint)
    {
        var title = pane.Pane.Kind == ChartPaneKind.Main
            ? $"{scene.Symbol}  {scene.PeriodLabel}"
              + (pane.Pane.Title is "" or "主图" ? "" : $"  ·  {pane.Pane.Title}")
            : pane.Pane.Title;
        DrawText(canvas, title, (float)(pane.Plot.X + 5), (float)(pane.Plot.Y + 15), SKTextAlign.Left, font, textPaint);
    }

    private static PriceRange RangeFor(
        ChartScene scene,
        ChartViewportSnapshot viewport,
        PaneLayout pane,
        IReadOnlyDictionary<string, PriceRange>? overrides) =>
        overrides is not null && overrides.TryGetValue(pane.Pane.Id, out var range)
            ? range
            : ChartRangeCalculator.ForPane(scene, viewport, pane);

    private static void DrawLatestPriceTags(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartLayoutResult layout,
        ChartTheme theme,
        SKFont font,
        IReadOnlyDictionary<string, PriceRange>? priceOverrides)
    {
        if (scene.Bars.Count == 0) return;
        var last = scene.Bars[^1];
        if (!last.IsValid) return;
        foreach (var pane in layout.Panes)
        {
            var range = RangeFor(scene, viewport, pane, priceOverrides);
            var scale = new PriceScale(pane.Plot, range);
            var tags = new List<(double Y, string Text, ChartColor Color, bool Main)>();
            if (pane.Pane.Kind == ChartPaneKind.Main)
            {
                var y = scale.PriceToY(last.Close);
                var isUp = last.Close >= last.Open;
                tags.Add((
                    y,
                    last.Close.ToString($"F{scene.PriceDecimals}"),
                    isUp ? theme.Up : theme.Down,
                    true));
                using var linePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1,
                    Color = ToColor(theme.LastPriceLine),
                    PathEffect = SKPathEffect.CreateDash([3f, 3f], 0f),
                };
                canvas.DrawLine(
                    (float)pane.Plot.X,
                    (float)y,
                    (float)pane.Plot.Right,
                    (float)y,
                    linePaint);
            }
            foreach (var series in scene.Series.Where(item => item.PaneId == pane.Pane.Id))
            {
                var value = double.NaN;
                for (var index = Math.Min(series.Values.Length, scene.Bars.Count) - 1; index >= 0; index--)
                {
                    if (double.IsFinite(series.Values[index]))
                    {
                        value = series.Values[index];
                        break;
                    }
                }
                if (!double.IsFinite(value)) continue;
                tags.Add((
                    scale.PriceToY(value),
                    FormatTagValue(value, pane.Pane.Kind, scene.PriceDecimals),
                    series.Color,
                    false));
            }
            if (tags.Count == 0) continue;
            tags.Sort((a, b) => a.Y.CompareTo(b.Y));
            var minY = pane.Plot.Y + 9;
            var maxY = pane.Plot.Bottom - 9;
            var previous = double.NegativeInfinity;
            for (var index = 0; index < tags.Count; index++)
            {
                var y = Math.Max(tags[index].Y, previous + 18);
                tags[index] = tags[index] with { Y = Math.Clamp(y, minY, maxY) };
                previous = tags[index].Y;
            }
            if (tags[^1].Y > maxY)
            {
                var shift = tags[^1].Y - maxY;
                for (var index = 0; index < tags.Count; index++)
                {
                    tags[index] = tags[index] with { Y = Math.Max(minY, tags[index].Y - shift) };
                }
            }
            foreach (var tag in tags)
            {
                DrawPriceTag(canvas, tag.Text, tag.Color, pane.PriceAxis, tag.Y, theme, font);
            }
        }
    }

    private static void DrawPriceTag(
        SKCanvas canvas,
        string text,
        ChartColor color,
        ChartRect axis,
        double y,
        ChartTheme theme,
        SKFont font)
    {
        using var textPaint = TextPaint(theme.Background);
        var width = Math.Min(
            (float)axis.Width - 2,
            MeasureText(text, font.Size, textPaint) + 8);
        var left = (float)axis.X + 1;
        var top = Math.Clamp((float)y - 8, (float)axis.Y + 1, (float)axis.Bottom - 17);
        using var fill = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = ToColor(color),
        };
        canvas.DrawRoundRect(new SKRect(left, top, left + width, top + 16), 3, 3, fill);
        DrawText(
            canvas,
            text,
            left + width / 2,
            top + 11.5f,
            SKTextAlign.Center,
            font,
            textPaint);
    }

    private static string FormatTagValue(double value, ChartPaneKind kind, int priceDecimals) =>
        kind switch
        {
            ChartPaneKind.Volume => FormatCompact(value),
            ChartPaneKind.Sub when Math.Abs(value) >= 1_000_000 => FormatCompact(value),
            _ => value.ToString($"F{priceDecimals}"),
        };

    private static void DrawTimeAxis(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartLayoutResult layout,
        SKPaint mutedPaint,
        SKPaint textPaint,
        SKFont font)
    {
        if (scene.Bars.Count == 0) return;
        canvas.DrawLine(
            (float)layout.TimeAxis.X,
            (float)layout.TimeAxis.Y,
            (float)layout.TimeAxis.Right,
            (float)layout.TimeAxis.Y,
            mutedPaint);
        var daily = scene.PeriodNs >= 86_400_000_000_000;
        var dateFormat = scene.Bars[^1].TimeMs - scene.Bars[0].TimeMs > 300L * 86_400_000
            ? "yyyy-MM"
            : "MM-dd";
        foreach (var tick in TickMath.BarTicks(scene.Bars, viewport, 7))
        {
            var x = (float)viewport.IndexToX(tick.Index, layout.TimeAxis.X, layout.TimeAxis.Width);
            canvas.DrawLine(x, (float)layout.TimeAxis.Y, x, (float)layout.TimeAxis.Y + 3, mutedPaint);
            var text = daily
                ? ChartTimeText.Date(tick.TimeMs, dateFormat)
                : ChartTimeText.Time(tick.TimeMs);
            var measured = MeasureText(text, font.Size, textPaint);
            var left = Math.Clamp(x - measured / 2, (float)layout.TimeAxis.X, (float)(layout.TimeAxis.Right - measured));
            DrawText(canvas, text, left, (float)layout.TimeAxis.Y + 17, SKTextAlign.Left, font, textPaint);
        }
    }

    private static void DrawCrosshair(
        SKCanvas canvas,
        ChartScene scene,
        ChartViewportSnapshot viewport,
        ChartLayoutResult layout,
        ChartCrosshairSnapshot crosshair,
        ChartTheme theme,
        SKFont font)
    {
        if (!crosshair.Visible) return;
        var x = (float)Math.Clamp(crosshair.X, layout.PlotArea.X, layout.PlotArea.Right);
        using var linePaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1,
            Color = ToColor(theme.Crosshair),
            PathEffect = SKPathEffect.CreateDash([4f, 4f], 0f),
        };
        canvas.DrawLine(x, (float)layout.PlotArea.Y, x, (float)layout.TimeAxis.Bottom, linePaint);

        var pane = layout.Panes.FirstOrDefault(item =>
            crosshair.Y >= item.Plot.Y && crosshair.Y <= item.Plot.Bottom);
        if (pane.Pane is not null)
        {
            var y = (float)crosshair.Y;
            canvas.DrawLine((float)pane.Plot.X, y, (float)pane.Plot.Right, y, linePaint);
            DrawLabel(
                canvas,
                crosshair.Price.ToString($"F{scene.PriceDecimals}"),
                (float)pane.PriceAxis.X,
                (float)pane.PriceAxis.Y,
                (float)pane.PriceAxis.Width,
                y - 9,
                theme,
                font);
        }

        if (crosshair.BarIndex >= 0 && crosshair.BarIndex < scene.Bars.Count)
        {
            var text = ChartTimeText.DateTime(scene.Bars[crosshair.BarIndex].TimeMs);
            DrawTimeLabelAt(canvas, text, x, layout.TimeAxis, theme, font);
            DrawHoverBarInfo(canvas, scene, layout, crosshair.BarIndex, theme, font);
        }
    }

    /// <summary>
    /// 主图左上角显示光标所在 K 线的 OHLCV、涨跌和振幅；标题下方两行，
    /// 背景半透明，避免文字压在蜡烛上不可读。
    /// </summary>
    private static void DrawHoverBarInfo(
        SKCanvas canvas,
        ChartScene scene,
        ChartLayoutResult layout,
        int barIndex,
        ChartTheme theme,
        SKFont font)
    {
        var info = ChartHoverInfo.Build(scene, barIndex);
        if (info is null) return;
        var main = layout.Panes.FirstOrDefault(pane => pane.Pane.Kind == ChartPaneKind.Main);
        if (main.Pane is null || main.Plot.Height < 60) return;
        var line1 = $"{info.Time}  {info.Ohlc}";
        var line2 = info.Stats;
        using var textPaint = TextPaint(theme.Text);
        using var tonePaint = TextPaint(info.IsUp ? theme.Up : theme.Down);
        var width = MathF.Min(
            (float)main.Plot.Width - 8,
            Math.Max(MeasureText(line1, font.Size, textPaint), MeasureText(line2, font.Size, textPaint)) + 10);
        if (width <= 20) return;
        var left = (float)main.Plot.X + 3;
        var top = (float)main.Plot.Y + 20;
        using var background = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = ToColor(theme.Panel).WithAlpha(232),
        };
        canvas.Save();
        canvas.ClipRect(new SKRect(
            (float)main.Plot.X,
            (float)main.Plot.Y,
            (float)main.Plot.Right,
            (float)main.Plot.Bottom));
        canvas.DrawRoundRect(new SKRect(left, top, left + width, top + 34), 3, 3, background);
        DrawText(canvas, line1, left + 5, top + 12, SKTextAlign.Left, font, textPaint);
        DrawText(canvas, line2, left + 5, top + 27, SKTextAlign.Left, font, tonePaint);
        canvas.Restore();
    }

    private static void DrawTimeLabelAt(
        SKCanvas canvas,
        string text,
        float centerX,
        ChartRect area,
        ChartTheme theme,
        SKFont font)
    {
        using var textPaint = TextPaint(theme.Text);
        var width = MathF.Min((float)area.Width - 2, MeasureText(text, font.Size, textPaint) + 10);
        var left = MathF.Max(
            (float)area.X + 1,
            MathF.Min(centerX - width / 2, (float)area.Right - width - 1));
        var top = (float)area.Y + 2;
        using var background = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = ToColor(theme.CrosshairLabel),
        };
        canvas.DrawRoundRect(new SKRect(left, top, left + width, top + 17), 3, 3, background);
        DrawText(
            canvas,
            text,
            left + width / 2,
            top + 12,
            SKTextAlign.Center,
            font,
            textPaint);
    }

    private static void DrawLabel(
        SKCanvas canvas,
        string text,
        float areaX,
        float areaY,
        float areaWidth,
        float y,
        ChartTheme theme,
        SKFont font,
        bool alignRight = true)
    {
        var padding = 4f;
        using var textPaint = TextPaint(theme.Text);
        var width = Math.Min(areaWidth - padding * 2, MeasureText(text, font.Size, textPaint) + padding * 2);
        var x = alignRight ? areaX + areaWidth - width - 1 : areaX + 1;
        var top = Math.Max(areaY + 1, y);
        using var background = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = ToColor(theme.CrosshairLabel),
        };
        canvas.DrawRoundRect(new SKRect(x, top, x + width, top + 17), 3, 3, background);
        var textX = alignRight ? x + width - padding : x + padding;
        DrawText(canvas, text, textX, top + 12, alignRight ? SKTextAlign.Right : SKTextAlign.Left, font, textPaint);
    }

    /// <summary>
    /// Chart labels may mix Latin and Chinese. Skia has no automatic font fallback
    /// for DrawText, so split into Latin (Roboto) and CJK (Noto Sans CJK) runs.
    /// </summary>
    private static void DrawText(
        SKCanvas canvas,
        string text,
        float x,
        float y,
        SKTextAlign align,
        SKFont font,
        SKPaint paint)
    {
        var runs = SplitFontRuns(text);
        if (runs.Count == 0) return;
        var total = runs.Sum(run => MeasureRun(run.Text, run.Cjk, font.Size, paint));
        var cursor = align switch
        {
            SKTextAlign.Center => x - total / 2,
            SKTextAlign.Right => x - total,
            _ => x,
        };
        foreach (var run in runs)
        {
            using var runFont = CreateFont(run.Cjk, font.Size);
            canvas.DrawText(run.Text, cursor, y, SKTextAlign.Left, runFont, paint);
            cursor += runFont.MeasureText(run.Text, paint);
        }
    }

    private static float MeasureText(string text, float size, SKPaint paint) =>
        SplitFontRuns(text).Sum(run => MeasureRun(run.Text, run.Cjk, size, paint));

    private static float MeasureRun(string text, bool cjk, float size, SKPaint paint)
    {
        using var font = CreateFont(cjk, size);
        return font.MeasureText(text, paint);
    }

    private static SKFont CreateFont(bool cjk, float size) =>
        new(cjk ? CjkTypeface : LatinTypeface, size);

    private static List<(string Text, bool Cjk)> SplitFontRuns(string text)
    {
        var runs = new List<(string Text, bool Cjk)>();
        if (string.IsNullOrEmpty(text)) return runs;
        var start = 0;
        var cjk = IsCjk(text[0]);
        for (var index = 1; index <= text.Length; index++)
        {
            var nextCjk = index < text.Length && IsCjk(text[index]);
            if (index < text.Length && nextCjk == cjk) continue;
            runs.Add((text[start..index], cjk));
            start = index;
            cjk = nextCjk;
        }
        return runs;
    }

    private static bool IsCjk(char value) =>
        value is >= '\u2E80' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\uFE30' and <= '\uFE4F'
            or >= '\uFF00' and <= '\uFFEF';

    private static string FormatCompact(double value)
    {
        var absolute = Math.Abs(value);
        return absolute switch
        {
            >= 1_000_000_000 => $"{value / 1_000_000_000:0.#}B",
            >= 1_000_000 => $"{value / 1_000_000:0.#}M",
            >= 1_000 => $"{value / 1_000:0.#}K",
            _ => value.ToString("0.#"),
        };
    }

    private static SKPaint Paint(ChartColor color, float strokeWidth) => new()
    {
        IsAntialias = true,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = strokeWidth,
        Color = ToColor(color),
    };

    private static SKPaint TextPaint(ChartColor color) => new()
    {
        IsAntialias = true,
        Style = SKPaintStyle.Fill,
        Color = ToColor(color),
    };

    private static SKColor ToColor(ChartColor color) => new(color.R, color.G, color.B, color.A);

    private static SKRect ToRect(ChartRect rect) =>
        new((float)rect.X, (float)rect.Y, (float)rect.Right, (float)rect.Bottom);
}
