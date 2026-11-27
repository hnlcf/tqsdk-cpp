using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace TqSdk.Layout;

/// <summary>
/// 布局内的浮动组件卡片（MDI 风格）：标题条可拖动，右上角关闭；
/// 松开鼠标时由 PanelLayoutView 检测空 panel 并停靠。
/// </summary>
internal sealed class FloatingPanelCard : Border
{
    private readonly Border _titleBar;
    private readonly Canvas _canvas;
    private bool _dragging;
    private Point _pressPosition;
    private double _startLeft;
    private double _startTop;

    public FloatingPanelCard(
        string nodeId,
        string component,
        string title,
        Control content,
        PanelLayoutTheme theme,
        Canvas canvas)
    {
        NodeId = nodeId;
        Component = component;
        Title = title;
        PanelContent = content;
        _canvas = canvas;
        Width = 460;
        Height = 340;
        Background = theme.Background;
        BorderBrush = theme.Border;
        BorderThickness = new Thickness(1);
        ClipToBounds = true;
        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = theme.Text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0),
        };
        var close = new Button
        {
            Content = "×",
            Width = 22,
            Height = 20,
            Padding = new Thickness(0),
            FontSize = 12,
            Background = Brushes.Transparent,
            Foreground = theme.Text,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 3, 0),
        };
        ToolTip.SetTip(close, "关闭组件");
        close.Click += (_, _) => CloseRequested?.Invoke(this);
        var move = new Button
        {
            Content = "⇄",
            Width = 22,
            Height = 20,
            Padding = new Thickness(0),
            FontSize = 12,
            Background = Brushes.Transparent,
            Foreground = theme.Text,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 1, 0),
            IsVisible = false,
        };
        ToolTip.SetTip(move, "移动到页面");
        var moveMenu = new MenuFlyout();
        move.Flyout = moveMenu;
        _moveButton = move;
        _moveMenu = moveMenu;
        var headerDock = new DockPanel();
        DockPanel.SetDock(close, Avalonia.Controls.Dock.Right);
        DockPanel.SetDock(move, Avalonia.Controls.Dock.Right);
        headerDock.Children.Add(move);
        headerDock.Children.Add(close);
        headerDock.Children.Add(titleText);
        _titleBar = new Border
        {
            Height = 26,
            Background = theme.FloatingHeader,
            BorderBrush = theme.Separator,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerDock,
            Cursor = new Cursor(StandardCursorType.SizeAll),
        };
        _titleBar.PointerPressed += OnTitlePressed;
        _titleBar.PointerMoved += OnTitleMoved;
        _titleBar.PointerReleased += OnTitleReleased;
        var root = new Grid { RowDefinitions = new RowDefinitions("26,*") };
        root.Children.Add(_titleBar);
        root.Children.Add(content);
        Grid.SetRow(content, 1);
        Child = root;
    }

    public string NodeId { get; }
    public string Component { get; }
    public string Title { get; }
    public Control PanelContent { get; }
    private readonly Button _moveButton = null!;
    private readonly MenuFlyout _moveMenu = null!;
    public event Action<FloatingPanelCard>? CloseRequested;
    public event Action<FloatingPanelCard>? DropRequested;
    public event Action<FloatingPanelCard, string>? MoveToPageRequested;

    public void SetMoveTargets(IReadOnlyList<(string Id, string Name)> targets)
    {
        _moveMenu.Items.Clear();
        foreach (var (id, name) in targets)
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) => MoveToPageRequested?.Invoke(this, id);
            _moveMenu.Items.Add(item);
        }
        _moveButton.IsVisible = targets.Count > 0;
    }

    public void MoveTo(double left, double top)
    {
        var maxLeft = Math.Max(0, _canvas.Bounds.Width - Width);
        var maxTop = Math.Max(0, _canvas.Bounds.Height - Height);
        Canvas.SetLeft(this, Math.Clamp(left, 0, maxLeft));
        Canvas.SetTop(this, Math.Clamp(top, 0, maxTop));
    }

    private void OnTitlePressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(_titleBar).Properties.IsLeftButtonPressed) return;
        if (args.Source is Visual visual
            && (visual is Button || visual.GetVisualAncestors().OfType<Button>().Any()))
        {
            return;
        }
        var canvasPoint = args.GetPosition(_canvas);
        _dragging = true;
        _pressPosition = canvasPoint;
        _startLeft = Canvas.GetLeft(this);
        _startTop = Canvas.GetTop(this);
        if (double.IsNaN(_startLeft)) _startLeft = 0;
        if (double.IsNaN(_startTop)) _startTop = 0;
        args.Pointer.Capture(_titleBar);
        args.Handled = true;
    }

    private void OnTitleMoved(object? sender, PointerEventArgs args)
    {
        if (!_dragging) return;
        var point = args.GetPosition(_canvas);
        var delta = point - _pressPosition;
        MoveTo(_startLeft + delta.X, _startTop + delta.Y);
        args.Handled = true;
    }

    private void OnTitleReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (!_dragging) return;
        _dragging = false;
        args.Pointer.Capture(null);
        DropRequested?.Invoke(this);
        args.Handled = true;
    }
}
