using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using TqSdk.Chart.Core;
using TqSdk.Chart.Skia;

namespace TqSdk.Chart.Avalonia;

public sealed class TqChartControl : Control
{
    private readonly TqChartRenderer _renderer = new();
    private readonly object _metricsGate = new();
    private ChartCrosshairSnapshot _crosshair;
    private ChartRenderMetrics _lastMetrics;
    private Point _dragOrigin;
    private bool _dragging;

    public TqChartControl()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public ChartScene? Scene { get; set; }

    private ChartTheme _palette = ChartTheme.Dark;
    public ChartTheme Palette
    {
        get => _palette;
        set
        {
            if (ReferenceEquals(_palette, value)) return;
            _palette = value;
            InvalidateVisual();
        }
    }
    public ChartViewport Viewport { get; } = new();
    public int InitialVisibleBars { get; set; } = 180;

    public ChartRenderMetrics LastMetrics
    {
        get
        {
            lock (_metricsGate) return _lastMetrics;
        }
    }

    public void SetScene(ChartScene scene, bool fit = true)
    {
        Scene = scene;
        if (fit) Viewport.FitToEnd(scene.Bars.Count, InitialVisibleBars);
        InvalidateVisual();
    }

    public void Fit()
    {
        if (Scene is null) return;
        Viewport.FitToEnd(Scene.Bars.Count, InitialVisibleBars);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var scene = Scene;
        if (scene is null || scene.Bars.Count == 0) return;
        context.Custom(new ChartDrawOperation(
            new Rect(Bounds.Size),
            _renderer,
            scene,
            new ChartViewportSnapshot(Viewport.StartIndex, Viewport.VisibleCount),
            _crosshair,
            Palette,
            metrics =>
            {
                lock (_metricsGate) _lastMetrics = metrics;
            }));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var scene = Scene;
        if (scene is null) return;
        var point = e.GetPosition(this);
        if (_dragging)
        {
            var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
            Viewport.PanPixels(point.X - _dragOrigin.X, layout.PlotArea.Width, scene.Bars.Count);
            _dragOrigin = point;
        }
        _crosshair = HitTestCrosshair(scene, point);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _crosshair = default;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        _dragOrigin = point.Position;
        _dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var scene = Scene;
        if (scene is null) return;
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        var point = e.GetPosition(this);
        if (!layout.PlotArea.Contains(point.X, point.Y)) return;
        var factor = e.Delta.Y > 0 ? 0.84 : 1.19;
        Viewport.ZoomAt(point.X, layout.PlotArea.X, layout.PlotArea.Width, factor, scene.Bars.Count);
        _crosshair = HitTestCrosshair(scene, point);
        InvalidateVisual();
        e.Handled = true;
    }

    private ChartCrosshairSnapshot HitTestCrosshair(ChartScene scene, Point point)
    {
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        var pane = layout.Panes.FirstOrDefault(item => item.Plot.Contains(point.X, point.Y));
        if (pane.Pane is null) return default;
        var snapshot = new ChartViewportSnapshot(Viewport.StartIndex, Viewport.VisibleCount);
        var index = (int)Math.Round(snapshot.XToIndex(point.X, pane.Plot.X, pane.Plot.Width));
        index = Math.Clamp(index, 0, scene.Bars.Count - 1);
        var range = ChartRangeCalculator.ForPane(scene, snapshot, pane);
        var price = new PriceScale(pane.Plot, range).YToPrice(point.Y);
        return new ChartCrosshairSnapshot(true, index, price, point.X, point.Y);
    }

    private sealed class ChartDrawOperation : ICustomDrawOperation
    {
        private readonly TqChartRenderer _renderer;
        private readonly ChartScene _scene;
        private readonly ChartViewportSnapshot _viewport;
        private readonly ChartCrosshairSnapshot _crosshair;
        private readonly ChartTheme _theme;
        private readonly Action<ChartRenderMetrics> _onRendered;

        public ChartDrawOperation(
            Rect bounds,
            TqChartRenderer renderer,
            ChartScene scene,
            ChartViewportSnapshot viewport,
            ChartCrosshairSnapshot crosshair,
            ChartTheme theme,
            Action<ChartRenderMetrics> onRendered)
        {
            Bounds = bounds;
            _renderer = renderer;
            _scene = scene;
            _viewport = viewport;
            _crosshair = crosshair;
            _theme = theme;
            _onRendered = onRendered;
        }

        public Rect Bounds { get; }

        public bool HitTest(Point p) => Bounds.Contains(p);

        public IntersectionResult HitTest(Geometry geometry)
        {
            var bounds = geometry.Bounds;
            return bounds.Right < Bounds.X
                || bounds.X > Bounds.Right
                || bounds.Bottom < Bounds.Y
                || bounds.Y > Bounds.Bottom
                ? IntersectionResult.Empty
                : IntersectionResult.Intersects;
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (!context.TryGetFeature<ISkiaSharpApiLeaseFeature>(out var feature) || feature is null) return;
            using var lease = feature.Lease();
            var metrics = _renderer.Render(
                lease.SkCanvas,
                Bounds.Width,
                Bounds.Height,
                _scene,
                _viewport,
                _crosshair,
                _theme);
            _onRendered(metrics);
        }

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
            // No unmanaged state owned by the operation.
        }
    }
}
