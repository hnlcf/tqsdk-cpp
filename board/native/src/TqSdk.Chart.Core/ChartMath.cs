namespace TqSdk.Chart.Core;

public static class ChartRangeCalculator
{
    public static PriceRange ForPane(
        ChartScene scene,
        ChartViewportSnapshot viewport,
        PaneLayout layout)
    {
        var (start, end) = viewport.VisibleRange(scene.Bars.Count, 0);
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        var found = false;

        if (layout.Pane.Kind == ChartPaneKind.Main)
        {
            for (var i = start; i < end; i++)
            {
                var bar = scene.Bars[i];
                if (!bar.IsValid) continue;
                min = Math.Min(min, bar.Low);
                max = Math.Max(max, bar.High);
                found = true;
            }
        }
        else if (layout.Pane.Kind == ChartPaneKind.Volume)
        {
            min = 0;
            for (var i = start; i < end; i++)
            {
                max = Math.Max(max, scene.Bars[i].Volume);
                found = true;
            }
        }

        foreach (var series in scene.Series.Where(item => item.PaneId == layout.Pane.Id))
        {
            for (var i = start; i < end && i < series.Values.Length; i++)
            {
                var value = series.Values[i];
                if (!double.IsFinite(value)) continue;
                min = Math.Min(min, value);
                max = Math.Max(max, value);
                found = true;
            }
        }

        if (!found) return new PriceRange(0, 1);
        return PriceRange.Padded(min, max);
    }
}

public static class TickMath
{
    public static double NiceStep(double rawStep)
    {
        if (!double.IsFinite(rawStep) || rawStep <= 0) return 1;
        var exponent = Math.Floor(Math.Log10(rawStep));
        var magnitude = Math.Pow(10, exponent);
        var normalized = rawStep / magnitude;
        var nice = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10;
        return nice * magnitude;
    }

    public static IReadOnlyList<double> NiceTicks(double min, double max, int target = 5)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || target <= 0) return [];
        if (max < min) (min, max) = (max, min);
        if (Math.Abs(max - min) < 1e-12) return [min];
        var step = NiceStep((max - min) / target);
        var first = Math.Ceiling(min / step) * step;
        var result = new List<double>();
        for (var value = first; value <= max + step * 1e-9 && result.Count < 128; value += step)
        {
            result.Add(Math.Abs(value) < step * 1e-9 ? 0 : value);
        }
        return result;
    }

    public static IReadOnlyList<BarTick> BarTicks(
        IReadOnlyList<Bar> bars,
        ChartViewportSnapshot viewport,
        int target = 6)
    {
        if (bars.Count == 0 || target <= 0) return [];
        var (start, end) = viewport.VisibleRange(bars.Count, 0);
        if (end <= start) return [];
        var rawStep = Math.Max(1, (int)Math.Round((end - start) / (double)target));
        var step = (int)NiceStep(rawStep);
        var first = (int)(Math.Ceiling(viewport.StartIndex / step) * step);
        var result = new List<BarTick>();
        for (var index = Math.Max(0, first); index < end && result.Count < 32; index += step)
        {
            if (index < start) continue;
            result.Add(new BarTick(index, bars[index].TimeMs));
        }
        return result;
    }
}

public readonly record struct BarTick(int Index, long TimeMs);

public static class ChartTimeText
{
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public static DateTimeOffset ToChinaTime(long unixMilliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).ToOffset(ChinaOffset);

    public static string Time(long unixMilliseconds, bool withSeconds = false) =>
        ToChinaTime(unixMilliseconds).ToString(withSeconds ? "HH:mm:ss" : "HH:mm");

    public static string Date(long unixMilliseconds, string format = "MM-dd") =>
        ToChinaTime(unixMilliseconds).ToString(format);

    public static string DateTime(long unixMilliseconds) =>
        ToChinaTime(unixMilliseconds).ToString("yyyy-MM-dd HH:mm:ss");
}
