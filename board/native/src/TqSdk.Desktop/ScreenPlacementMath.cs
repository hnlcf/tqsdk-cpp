using Avalonia;

namespace TqSdk.Desktop;

/// <summary>
/// 多显示器窗口位置修正的纯计算：缩放比例只影响窗口像素尺寸，工作区坐标仍用
/// 物理像素。窗口只要与某个显示器有交集就保留，否则居中到主显示器。
/// </summary>
internal static class ScreenPlacementMath
{
    public const int MinVisibleX = 80;
    public const int MinVisibleY = 40;

    public static PixelPoint Clamp(
        PixelPoint position,
        double width,
        double height,
        double renderScaling,
        IReadOnlyList<PixelRect> workingAreas,
        PixelRect? primaryWorkingArea)
    {
        if (workingAreas.Count == 0) return position;
        var scaling = double.IsFinite(renderScaling) && renderScaling > 0 ? renderScaling : 1;
        var pixelWidth = (int)Math.Ceiling(width * scaling);
        var pixelHeight = (int)Math.Ceiling(height * scaling);
        PixelRect? screen = null;
        long bestIntersection = 0;
        foreach (var area in workingAreas)
        {
            var intersectionWidth =
                Math.Min(area.Right, position.X + pixelWidth) - Math.Max(area.X, position.X);
            var intersectionHeight =
                Math.Min(area.Bottom, position.Y + pixelHeight) - Math.Max(area.Y, position.Y);
            if (intersectionWidth <= 0 || intersectionHeight <= 0) continue;
            var intersection = (long)intersectionWidth * intersectionHeight;
            if (intersection <= bestIntersection) continue;
            bestIntersection = intersection;
            screen = area;
        }
        if (screen is null)
        {
            var area = primaryWorkingArea ?? workingAreas[0];
            return new PixelPoint(
                area.X + Math.Max(0, (area.Width - pixelWidth) / 2),
                area.Y + Math.Max(0, (area.Height - pixelHeight) / 2));
        }
        var target = screen.Value;
        var x = Math.Clamp(
            position.X,
            target.X - pixelWidth + MinVisibleX,
            target.Right - MinVisibleX);
        var y = Math.Clamp(
            position.Y,
            target.Y,
            Math.Max(target.Y, target.Bottom - MinVisibleY));
        return new PixelPoint(x, y);
    }
}
