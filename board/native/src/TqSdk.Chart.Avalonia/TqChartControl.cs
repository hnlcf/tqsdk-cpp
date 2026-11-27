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
    private bool _resizingPanes;
    private int _resizePaneIndex;
    private double _resizeStartY;
    private double[] _resizeStartHeights = [];
    private static readonly Cursor ResizeCursor = new(StandardCursorType.SizeNorthSouth);

    /// <summary>用户拖动 pane 分隔条时发出新的 pane 像素高度数组。</summary>
    public event EventHandler<ChartPaneResizeEventArgs>? PaneResizeRequested;

    /// <summary>图表获得焦点后 Ctrl+滚轮发出 -1（更短周期）或 +1（更长周期）。</summary>
    public event EventHandler<int>? PeriodStepRequested;

    /// <summary>
    /// 拖动已到达最左端时触发；宿主应请求更早的 K 线并调用 SetScene(fit:false)。
    /// HistoryLoading 为 true 时不会重复触发。
    /// </summary>
    public event EventHandler? HistoryRequested;

    /// <summary>宿主设置：正在加载更早历史，避免同一拖动重复请求。</summary>
    public bool HistoryLoading { get; set; }

    /// <summary>当前绘图工具；None 恢复普通平移。</summary>
    public ChartDrawingTool DrawingTool { get; set; } = ChartDrawingTool.None;

    /// <summary>文字工具创建时使用的文本。</summary>
    public string DrawingText { get; set; } = "标注";

    /// <summary>用户完成一次绘图后发出；宿主负责把 drawing 加入场景。</summary>
    public event EventHandler<ChartDrawingEventArgs>? DrawingCreated;

    private DrawingAnchor? _drawingStart;
    private readonly Dictionary<string, PriceRange> _priceOverrides = new(StringComparer.Ordinal);
    private string? _priceAxisPane;
    private double _priceAxisStartY;
    private PriceRange _priceAxisStartRange;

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
    public int RightPaddingBars { get; set; } = 6;

    public ChartRenderMetrics LastMetrics
    {
        get
        {
            lock (_metricsGate) return _lastMetrics;
        }
    }

    public void SetScene(ChartScene scene, bool fit = true)
    {
        if (Scene is not null
            && (!string.Equals(Scene.Symbol, scene.Symbol, StringComparison.Ordinal)
                || !string.Equals(Scene.PeriodLabel, scene.PeriodLabel, StringComparison.Ordinal)))
        {
            _priceOverrides.Clear();
        }
        Scene = scene;
        if (fit) Viewport.FitToEnd(scene.Bars.Count, InitialVisibleBars, RightPaddingBars);
        InvalidateVisual();
    }

    public void Fit()
    {
        if (Scene is null) return;
        Viewport.FitToEnd(Scene.Bars.Count, InitialVisibleBars, RightPaddingBars);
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
            _priceOverrides,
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
        if (_priceAxisPane is not null && scene.Panes.Any(pane => pane.Id == _priceAxisPane))
        {
            var factor = Math.Clamp(Math.Exp((point.Y - _priceAxisStartY) / 120.0), 0.2, 5.0);
            var center = (_priceAxisStartRange.Min + _priceAxisStartRange.Max) / 2;
            var half = (_priceAxisStartRange.Max - _priceAxisStartRange.Min) * factor / 2;
            _priceOverrides[_priceAxisPane] = new PriceRange(center - half, center + half);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_drawingStart is not null)
        {
            _crosshair = HitTestCrosshair(scene, point);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_resizingPanes)
        {
            var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
            if (_resizePaneIndex >= 0 && _resizePaneIndex + 1 < _resizeStartHeights.Length)
            {
                var heights = (double[])_resizeStartHeights.Clone();
                var total = heights[_resizePaneIndex] + heights[_resizePaneIndex + 1];
                var min = Math.Min(40, total / 2);
                var upper = Math.Clamp(
                    heights[_resizePaneIndex] + (point.Y - _resizeStartY),
                    min,
                    total - min);
                heights[_resizePaneIndex] = upper;
                heights[_resizePaneIndex + 1] = total - upper;
                PaneResizeRequested?.Invoke(this, new ChartPaneResizeEventArgs(heights));
            }
            e.Handled = true;
            InvalidateVisual();
            return;
        }
        if (_dragging)
        {
            var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
            var deltaX = point.X - _dragOrigin.X;
            Viewport.PanPixels(deltaX, layout.PlotArea.Width, scene.Bars.Count);
            _dragOrigin = point;
            if (!HistoryLoading && deltaX > 0 && Viewport.StartIndex <= 0.5 && scene.Bars.Count > 0)
            {
                HistoryLoading = true;
                HistoryRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        Cursor = HitTestSeparator(scene, point, out _)
                 || HitTestPriceAxis(scene, point, out _)
            ? ResizeCursor
            : Cursor.Default;
        _crosshair = HitTestCrosshair(scene, point);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_resizingPanes) Cursor = Cursor.Default;
        _crosshair = default;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        Focus();
        var scene = Scene;
        if (scene is not null && HitTestPriceAxis(scene, point.Position, out var axisPane))
        {
            _priceAxisPane = axisPane.Pane.Id;
            _priceAxisStartY = point.Position.Y;
            _priceAxisStartRange = RangeFor(
                scene,
                new ChartViewportSnapshot(Viewport.StartIndex, Viewport.VisibleCount),
                axisPane);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (scene is not null
            && DrawingTool != ChartDrawingTool.None
            && TryResolveDrawingAnchor(scene, point.Position, out var drawingStart))
        {
            _drawingStart = drawingStart;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (scene is not null && HitTestSeparator(scene, point.Position, out var separator))
        {
            var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
            _resizingPanes = true;
            _resizePaneIndex = separator;
            _resizeStartY = point.Position.Y;
            _resizeStartHeights = layout.Panes.Select(pane => pane.Plot.Height).ToArray();
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        _dragOrigin = point.Position;
        _dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_priceAxisPane is not null)
        {
            _priceAxisPane = null;
            Cursor = Cursor.Default;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (_drawingStart is { } start)
        {
            _drawingStart = null;
            var end = start;
            var scene = Scene;
            if (scene is not null
                && TryResolveDrawingAnchor(scene, e.GetPosition(this), out var resolved))
            {
                end = resolved;
            }
            var kind = DrawingTool switch
            {
                ChartDrawingTool.HorizontalLine => ChartDrawingKind.HorizontalLine,
                ChartDrawingTool.TrendLine => ChartDrawingKind.TrendLine,
                ChartDrawingTool.Fibonacci => ChartDrawingKind.Fibonacci,
                ChartDrawingTool.Text => ChartDrawingKind.Text,
                _ => ChartDrawingKind.HorizontalLine,
            };
            if (kind == ChartDrawingKind.HorizontalLine)
            {
                end = start;
            }
            if (kind == ChartDrawingKind.Text)
            {
                end = start;
            }
            var drawing = new ChartDrawing(
                Guid.NewGuid().ToString("N"),
                start.PaneId,
                kind,
                start.Index,
                start.Price,
                end.Index,
                end.Price,
                kind == ChartDrawingKind.Text ? DrawingText : "",
                Palette.Accent,
                1.2);
            DrawingCreated?.Invoke(this, new ChartDrawingEventArgs(drawing));
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        _dragging = false;
        _resizingPanes = false;
        Cursor = Cursor.Default;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var scene = Scene;
        if (scene is null) return;
        if (IsFocused && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            PeriodStepRequested?.Invoke(this, e.Delta.Y > 0 ? -1 : 1);
            e.Handled = true;
            return;
        }
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        var point = e.GetPosition(this);
        if (!layout.PlotArea.Contains(point.X, point.Y)) return;
        var factor = e.Delta.Y > 0 ? 0.84 : 1.19;
        Viewport.ZoomAt(point.X, layout.PlotArea.X, layout.PlotArea.Width, factor, scene.Bars.Count);
        _crosshair = HitTestCrosshair(scene, point);
        InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>
    /// 命中 pane 顶部分隔线（容差 ±4px）。返回的 index 是分隔条上方的 pane，
    /// 拖拽时同时调整该 pane 与下一个 pane 的高度。
    /// </summary>
    private bool HitTestSeparator(ChartScene scene, Point point, out int upperPaneIndex)
    {
        upperPaneIndex = -1;
        if (scene.Panes.Count < 2) return false;
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        if (point.Y > layout.PlotArea.Bottom + 4) return false;
        for (var index = 1; index < layout.Panes.Count; index++)
        {
            var boundary = layout.Panes[index].Plot.Y - ChartLayoutEngine.PaneGap / 2;
            if (Math.Abs(point.Y - boundary) <= 4)
            {
                upperPaneIndex = index - 1;
                return true;
            }
        }
        return false;
    }

    private bool HitTestPriceAxis(ChartScene scene, Point point, out PaneLayout pane)
    {
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        pane = layout.Panes.FirstOrDefault(item => item.PriceAxis.Contains(point.X, point.Y))!;
        return pane.Pane is not null;
    }

    private PriceRange RangeFor(
        ChartScene scene,
        ChartViewportSnapshot snapshot,
        PaneLayout pane) =>
        _priceOverrides.TryGetValue(pane.Pane.Id, out var range)
            ? range
            : ChartRangeCalculator.ForPane(scene, snapshot, pane);

    private bool TryResolveDrawingAnchor(
        ChartScene scene,
        Point point,
        out DrawingAnchor anchor)
    {
        anchor = default;
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        var pane = layout.Panes.FirstOrDefault(item => item.Plot.Contains(point.X, point.Y));
        if (pane.Pane is null) return false;
        var snapshot = new ChartViewportSnapshot(Viewport.StartIndex, Viewport.VisibleCount);
        var index = (int)Math.Round(snapshot.XToIndex(point.X, pane.Plot.X, pane.Plot.Width));
        index = Math.Clamp(index, 0, Math.Max(0, scene.Bars.Count - 1));
        var range = RangeFor(scene, snapshot, pane);
        var price = new PriceScale(pane.Plot, range).YToPrice(point.Y);
        anchor = new DrawingAnchor(pane.Pane.Id, index, price);
        return true;
    }

    private readonly record struct DrawingAnchor(string PaneId, int Index, double Price);

    private ChartCrosshairSnapshot HitTestCrosshair(ChartScene scene, Point point)
    {
        var layout = ChartLayoutEngine.Compute(Bounds.Width, Bounds.Height, scene.Panes);
        var pane = layout.Panes.FirstOrDefault(item => item.Plot.Contains(point.X, point.Y));
        if (pane.Pane is null) return default;
        var snapshot = new ChartViewportSnapshot(Viewport.StartIndex, Viewport.VisibleCount);
        var index = (int)Math.Round(snapshot.XToIndex(point.X, pane.Plot.X, pane.Plot.Width));
        index = Math.Clamp(index, 0, scene.Bars.Count - 1);
        var range = RangeFor(scene, snapshot, pane);
        var price = new PriceScale(pane.Plot, range).YToPrice(point.Y);
        return new ChartCrosshairSnapshot(true, index, price, point.X, point.Y);
    }

    public sealed class ChartDrawingEventArgs(ChartDrawing drawing) : EventArgs
    {
        public ChartDrawing Drawing { get; } = drawing;
    }

    private sealed class ChartDrawOperation : ICustomDrawOperation
    {
        private readonly TqChartRenderer _renderer;
        private readonly ChartScene _scene;
        private readonly ChartViewportSnapshot _viewport;
        private readonly ChartCrosshairSnapshot _crosshair;
        private readonly ChartTheme _theme;
        private readonly IReadOnlyDictionary<string, PriceRange> _priceOverrides;
        private readonly Action<ChartRenderMetrics> _onRendered;

        public ChartDrawOperation(
            Rect bounds,
            TqChartRenderer renderer,
            ChartScene scene,
            ChartViewportSnapshot viewport,
            ChartCrosshairSnapshot crosshair,
            ChartTheme theme,
            IReadOnlyDictionary<string, PriceRange> priceOverrides,
            Action<ChartRenderMetrics> onRendered)
        {
            Bounds = bounds;
            _renderer = renderer;
            _scene = scene;
            _viewport = viewport;
            _crosshair = crosshair;
            _theme = theme;
            _priceOverrides = priceOverrides;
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
                _theme,
                _priceOverrides);
            _onRendered(metrics);
        }

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
            // No unmanaged state owned by the operation.
        }
    }
}

public sealed class ChartPaneResizeEventArgs(IReadOnlyList<double> heights) : EventArgs
{
    public IReadOnlyList<double> Heights { get; } = heights;
}
