using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace TqSdk.Layout;

/// <summary>组件工厂：布局模型只描述“哪个 panel 放什么组件”，控件由宿主提供。</summary>
public sealed class PanelLayoutTheme
{
    public IBrush Separator { get; init; } = Brushes.DarkRed;
    public IBrush Selection { get; init; } = Brushes.DeepSkyBlue;
    public IBrush Background { get; init; } = Brushes.Black;
    public IBrush FloatingHeader { get; init; } = Brushes.DimGray;
    public IBrush Border { get; init; } = Brushes.DimGray;
    public IBrush Text { get; init; } = Brushes.Gainsboro;
    public IBrush Button { get; init; } = Brushes.Transparent;
}

public interface IPanelComponentFactory
{
    Control Create(PanelLayoutNode panel);
    void Dispose(PanelLayoutNode panel, Control control);
}

/// <summary>
/// 自研递归 Panel 布局宿主：
/// - SplitNode 变成可拖拽 Grid + GridSplitter；
/// - PanelNode 变成带标题栏、浮动、关闭、切分菜单的 PanelFrame；
/// - 组件控件由 IPanelComponentFactory 创建，布局模型可独立序列化。
/// 这是后续替换 Dock 的基础控件。
/// </summary>
public sealed class PanelLayoutView : UserControl
{
    private readonly PageLayout _page;
    private readonly IPanelComponentFactory _factory;
    private readonly Func<PanelLayoutNode> _newPanelFactory;
    private readonly Dictionary<string, Control> _controls = new(StringComparer.Ordinal);
    private readonly PanelLayoutTheme _theme;
    private readonly Dictionary<string, Border> _frames = new(StringComparer.Ordinal);
    private static readonly List<PanelLayoutView> ActiveViews = [];
    private readonly ContentControl _layoutHost = new();
    private readonly Canvas _floatingLayer = new() { ClipToBounds = true };
    private readonly Dictionary<string, FloatingPanelCard> _floatingCards = new(StringComparer.Ordinal);
    private IReadOnlyList<(string Id, string Name)> _moveTargets = [];
    private FloatingPanelCard? _lastFloatingCard;
    private string? _selectedPanelId;

    public PanelLayoutView(
        PageLayout page,
        IPanelComponentFactory factory,
        Func<PanelLayoutNode> newPanelFactory,
        PanelLayoutTheme? theme = null)
    {
        _page = page;
        _factory = factory;
        _newPanelFactory = newPanelFactory;
        _theme = theme ?? new PanelLayoutTheme();
        ActiveViews.Add(this);
        var root = new Grid();
        root.Children.Add(_layoutHost);
        root.Children.Add(_floatingLayer);
        Content = root;
        Rebuild();
    }

    public event EventHandler? LayoutChanged;
    public event EventHandler<string?>? SelectedPanelChanged;
    public event EventHandler<FloatingMoveRequestedEventArgs>? FloatingMoveRequested;
    public string? PanelComponent(string panelId) => _page.FindPanel(panelId)?.Component;

    /// <summary>自动化测试：把最后一个浮动卡片移到指定空 panel 中心并走一次停靠判定。</summary>
    public bool MoveLastFloatingToEmpty(string emptyPanelId)
    {
        var card = _lastFloatingCard;
        var frame = _frames.GetValueOrDefault(emptyPanelId);
        if (card is null || frame is null) return false;
        var center = frame.TranslatePoint(
            new Point(frame.Bounds.Width / 2, frame.Bounds.Height / 2),
            this);
        if (center is null) return false;
        card.MoveTo(center.Value.X - card.Width / 2, center.Value.Y - card.Height / 2);
        return TryDockFloatingCard(card);
    }
    public string? SelectedPanelId => _selectedPanelId;

    /// <summary>把组件加入当前选中的空 panel；选中非空 panel 时按右侧切分新 panel。</summary>
    public bool AddComponentToSelected(string component, string title)
    {
        var target = _selectedPanelId is null ? null : _page.FindPanel(_selectedPanelId);
        if (target is not null && target.Component == "empty")
        {
            _controls.Remove(target.Id, out var old);
            if (old is not null)
            {
                Detach(old);
                _factory.Dispose(target, old);
            }
            target.Component = component;
            target.Title = title;
            target.Collapsed = false;
            Rebuild();
            SelectPanel(target.Id);
            return true;
        }

        var panel = new PanelLayoutNode { Component = component, Title = title };
        if (target is not null)
        {
            LayoutOperations.Split(_page, target.Id, SplitOrientation.Horizontal, panel, 0.35);
        }
        else
        {
            AddPanel(panel);
        }
        Rebuild();
        SelectPanel(panel.Id);
        return true;
    }

    /// <summary>程序化选中 panel；空 panel 可用于后续添加组件。</summary>
    public void SelectPanel(string? panelId)
    {
        _selectedPanelId = panelId is not null && _page.FindPanel(panelId) is not null
            ? panelId
            : null;
        foreach (var (id, frame) in _frames)
        {
            var selected = id == _selectedPanelId;
            frame.BorderBrush = selected ? _theme.Selection : Brushes.Transparent;
            frame.BorderThickness = selected ? new Thickness(1) : new Thickness(0);
        }
        SelectedPanelChanged?.Invoke(this, _selectedPanelId);
    }

    public void SetFloatingMoveTargets(IReadOnlyList<(string Id, string Name)> targets)
    {
        _moveTargets = targets;
        foreach (var card in _floatingCards.Values) card.SetMoveTargets(targets);
    }

    public void CompleteFloatingMove(object token)
    {
        if (token is FloatingPanelCard card) RemoveFloatingCard(card, disposeContent: true);
    }

    /// <summary>折叠/展开任意 panel 或 split 子树；折叠后不占布局空间。</summary>
    public bool SetCollapsed(string nodeId, bool collapsed)
    {
        var node = _page.FindNode(nodeId);
        if (node is null) return false;
        switch (node)
        {
            case PanelLayoutNode panel when panel.Collapsed == collapsed:
            case SplitLayoutNode split when split.Collapsed == collapsed:
                return true;
            case PanelLayoutNode panel:
                panel.Collapsed = collapsed;
                break;
            case SplitLayoutNode split:
                split.Collapsed = collapsed;
                break;
            default:
                return false;
        }
        Rebuild();
        return true;
    }

    public bool IsCollapsed(string nodeId) => _page.FindNode(nodeId) switch
    {
        PanelLayoutNode panel => panel.Collapsed,
        SplitLayoutNode split => split.Collapsed,
        _ => false,
    };

    /// <summary>向当前页面添加一个 panel；页面为空时直接成为根。</summary>
    public bool AddPanel(PanelLayoutNode panel)
    {
        if (_page.Root is null)
        {
            _page.Root = panel;
        }
        else
        {
            var target = _page.Panels().FirstOrDefault();
            if (target is null)
            {
                _page.Root = panel;
            }
            else
            {
                LayoutOperations.Split(_page, target.Id, SplitOrientation.Horizontal, panel, 0.3);
            }
        }
        Rebuild();
        return true;
    }

    /// <summary>供页面命令/自动化测试使用：按 panel id 浮动。</summary>
    public bool FloatPanel(string panelId)
    {
        var panel = _page.FindPanel(panelId);
        if (panel is null || !_controls.TryGetValue(panelId, out var content)) return false;
        FloatPanel(panel, content);
        return true;
    }

    /// <summary>供页面命令/自动化测试使用：按 panel id 关闭并删除布局节点。</summary>
    public bool ClosePanel(string panelId)
    {
        var panel = _page.FindPanel(panelId);
        if (panel is null || !_controls.TryGetValue(panelId, out var content)) return false;
        ClosePanel(panel, content);
        return true;
    }

    /// <summary>关闭当前选中的 panel；Ctrl+W 等宿主快捷键使用。</summary>
    public bool CloseSelectedPanel() =>
        _selectedPanelId is not null && ClosePanel(_selectedPanelId);

    /// <summary>按 panel id 清空内容但保留空 slot，供添加组件/拖放停靠。</summary>
    public bool ClearPanel(string panelId)
    {
        var panel = _page.FindPanel(panelId);
        if (panel is null || !_controls.TryGetValue(panelId, out var content)) return false;
        ClearPanel(panel, content);
        return true;
    }

    internal sealed record EmptyPanelHit(PanelLayoutView View, PanelLayoutNode Panel);

    internal static EmptyPanelHit? FindEmptyAt(PixelPoint screen)
    {
        foreach (var view in ActiveViews.ToArray())
        {
            var top = TopLevel.GetTopLevel(view);
            if (top is null) continue;
            var scaling = top.RenderScaling;
            foreach (var (id, frame) in view._frames)
            {
                var panel = view._page.FindPanel(id);
                if (panel is null || panel.Component != "empty") continue;
                var origin = frame.PointToScreen(new Point(0, 0));
                var width = (int)Math.Ceiling(frame.Bounds.Width * scaling);
                var height = (int)Math.Ceiling(frame.Bounds.Height * scaling);
                if (screen.X >= origin.X && screen.X <= origin.X + width
                    && screen.Y >= origin.Y && screen.Y <= origin.Y + height)
                {
                    Debug($"[layout] empty hit view={view.GetHashCode()} panel={panel.Id} point={screen}");
                    return new EmptyPanelHit(view, panel);
                }
            }
        }
        return null;
    }

    /// <summary>按浮动卡片在屏幕上的矩形找重叠面积最大的空 panel；至少覆盖 35%。</summary>
    internal static EmptyPanelHit? FindEmptyForRect(PixelRect rect)
    {
        var area = Math.Max(1L, (long)rect.Width * rect.Height);
        EmptyPanelHit? best = null;
        long bestArea = 0;
        foreach (var view in ActiveViews.ToArray())
        {
            var top = TopLevel.GetTopLevel(view);
            if (top is null) continue;
            var scaling = top.RenderScaling;
            foreach (var (id, frame) in view._frames)
            {
                var panel = view._page.FindPanel(id);
                if (panel is null || panel.Component != "empty") continue;
                var origin = frame.PointToScreen(new Point(0, 0));
                var right = origin.X + (int)Math.Ceiling(frame.Bounds.Width * scaling);
                var bottom = origin.Y + (int)Math.Ceiling(frame.Bounds.Height * scaling);
                var x1 = Math.Max(origin.X, rect.X);
                var y1 = Math.Max(origin.Y, rect.Y);
                var x2 = Math.Min(right, rect.X + rect.Width);
                var y2 = Math.Min(bottom, rect.Y + rect.Height);
                if (x2 <= x1 || y2 <= y1) continue;
                var overlap = (long)(x2 - x1) * (y2 - y1);
                if (overlap <= bestArea) continue;
                bestArea = overlap;
                best = new EmptyPanelHit(view, panel);
            }
        }
        return bestArea >= area * 35 / 100 ? best : null;
    }

    internal bool DockFloating(
        PanelLayoutNode target,
        string component,
        string title,
        Control content)
    {
        Debug($"[layout] dock floating component={component} target={target.Id} parent={content.Parent?.GetType().Name}");
        if (target.Component != "empty") return false;
        Detach(content);
        _controls.Remove(target.Id, out var old);
        if (old is not null) _factory.Dispose(target, old);
        target.Component = component;
        target.Title = title;
        target.Collapsed = false;
        _controls[target.Id] = content;
        Rebuild();
        SelectPanel(target.Id);
        Debug($"[layout] docked {component} -> {target.Id} now={target.Component}");
        return true;
    }

    public void Rebuild()
    {
        // 同一页面的组件实例必须保留（图表、行情控件和表格都有状态）。
        // Content=null 会先把旧视觉树摘除，再把缓存控件挂到新树。
        // 先把缓存组件从旧视觉树摘下来；否则 Content=null 只是摘掉整棵树，
        // 旧 Grid 仍然持有子控件，重新挂到新 Grid 时会产生空布局。
        foreach (var control in _controls.Values.ToList())
        {
            Detach(control);
        }
        _frames.Clear();
        var old = _layoutHost.Content;
        _layoutHost.Content = null;
        Debug($"[layout] rebuild old={old?.GetType().Name}");
        RestoreFloatingCards();
        _layoutHost.Content = _page.Root is null
            ? new TextBlock
            {
                Text = "页面为空；右键 panel 或添加组件。",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray,
            }
            : BuildNode(_page.Root);
        SelectPanel(_selectedPanelId);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void Detach(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case Border border:
                if (ReferenceEquals(border.Child, control)) border.Child = null;
                break;
            case ContentPresenter presenter:
                if (ReferenceEquals(presenter.Content, control)) presenter.Content = null;
                break;
            case ContentControl contentControl:
                if (ReferenceEquals(contentControl.Content, control)) contentControl.Content = null;
                break;
        }
    }

    private static void Debug(string message)
    {
        if (Environment.GetEnvironmentVariable("TQSDK_LAYOUT_DEBUG") == "1")
        {
            Console.Error.WriteLine(message);
        }
    }

    private Control BuildNode(LayoutNode node) => node switch
    {
        PanelLayoutNode panel => BuildPanel(panel),
        SplitLayoutNode split => BuildSplit(split),
        _ => new Border(),
    };

    private Control BuildPanel(PanelLayoutNode panel)
    {
        Control content;
        if (panel.Component == "empty")
        {
            content = new Border
            {
                Background = Brushes.Transparent,
                Child = new TextBlock
                {
                    Text = "空 Panel\n点击选中，再从顶部组件按钮添加",
                    Foreground = _theme.Text,
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                },
            };
        }
        else if (!_controls.TryGetValue(panel.Id, out content!))
        {
            content = _factory.Create(panel);
            _controls[panel.Id] = content;
        }
        Debug($"[layout] panel={panel.Id} parent={content.Parent?.GetType().Name} visible={content.IsVisible}");
        content.ClipToBounds = true;
        content.ContextMenu = CreatePanelMenu(panel, content);
        var frame = new Border
        {
            Child = content,
            Background = Brushes.Transparent,
            ClipToBounds = true,
            BorderThickness = new Thickness(0),
            ContextMenu = CreatePanelMenu(panel, content),
        };
        frame.PointerPressed += (_, args) =>
        {
            SelectPanel(panel.Id);
            args.Handled = false;
        };
        _frames[panel.Id] = frame;
        if (panel.Id == _selectedPanelId)
        {
            frame.BorderBrush = _theme.Selection;
            frame.BorderThickness = new Thickness(1);
        }
        return frame;
    }

    private ContextMenu CreatePanelMenu(PanelLayoutNode panel, Control content)
    {
        var menu = new ContextMenu();
        var splitRight = new MenuItem { Header = "向右切分" };
        splitRight.Click += (_, _) => SplitPanel(panel.Id, SplitOrientation.Horizontal);
        var splitDown = new MenuItem { Header = "向下切分" };
        splitDown.Click += (_, _) => SplitPanel(panel.Id, SplitOrientation.Vertical);
        var floatItem = new MenuItem { Header = "浮动" };
        floatItem.Click += (_, _) => FloatPanel(panel, content);
        var clearItem = new MenuItem { Header = "清空（保留空位）" };
        clearItem.Click += (_, _) => ClearPanel(panel, content);
        var closeItem = new MenuItem { Header = "关闭 panel" };
        closeItem.Click += (_, _) => ClosePanel(panel, content);
        menu.Items.Add(splitRight);
        menu.Items.Add(splitDown);
        menu.Items.Add(new Separator());
        menu.Items.Add(floatItem);
        menu.Items.Add(clearItem);
        menu.Items.Add(closeItem);
        return menu;
    }

    private Button ToolButton(string label, string tip, Action action)
    {
        var button = new Button
        {
            Content = label,
            Width = 24,
            Height = 20,
            Padding = new Thickness(0),
            FontSize = 10,
            Background = _theme.Button,
            Foreground = _theme.Text,
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private static bool IsCollapsedNode(LayoutNode node) => node switch
    {
        PanelLayoutNode panel => panel.Collapsed,
        SplitLayoutNode split => split.Collapsed,
        _ => false,
    };

    private Control BuildSplit(SplitLayoutNode split)
    {
        if (split.Children.Count == 0) return new Border();
        var horizontal = split.Orientation == SplitOrientation.Horizontal;
        var grid = new Grid();
        var children = new List<Control>();
        for (var i = 0; i < split.Children.Count; i++)
        {
            var child = split.Children[i];
            var childControl = BuildNode(child.Node);
            children.Add(childControl);
            var collapsed = IsCollapsedNode(child.Node);
            childControl.IsVisible = !collapsed;
            var nextCollapsed = i + 1 < split.Children.Count
                && IsCollapsedNode(split.Children[i + 1].Node);
            if (horizontal)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(
                    collapsed ? new GridLength(0) : new GridLength(Math.Max(0.01, child.Weight), GridUnitType.Star)));
                grid.Children.Add(childControl);
                Grid.SetColumn(childControl, i * 2);
                if (i < split.Children.Count - 1)
                {
                    var showSplitter = !collapsed && !nextCollapsed;
                    grid.ColumnDefinitions.Add(new ColumnDefinition(
                        showSplitter ? new GridLength(4) : new GridLength(0)));
                    if (showSplitter)
                    {
                        var splitter = new GridSplitter
                        {
                            Width = 4,
                            Background = Brushes.Transparent,
                            ResizeDirection = GridResizeDirection.Columns,
                            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                        };
                        grid.Children.Add(splitter);
                        Grid.SetColumn(splitter, i * 2 + 1);
                        AddSplitterLine(grid, splitter, horizontal: true);
                        AttachCommit(splitter, split, children, horizontal: true);
                    }
                }
            }
            else
            {
                grid.RowDefinitions.Add(new RowDefinition(
                    collapsed ? new GridLength(0) : new GridLength(Math.Max(0.01, child.Weight), GridUnitType.Star)));
                grid.Children.Add(childControl);
                Grid.SetRow(childControl, i * 2);
                if (i < split.Children.Count - 1)
                {
                    var showSplitter = !collapsed && !nextCollapsed;
                    grid.RowDefinitions.Add(new RowDefinition(
                        showSplitter ? new GridLength(4) : new GridLength(0)));
                    if (showSplitter)
                    {
                        var splitter = new GridSplitter
                        {
                            Height = 4,
                            Background = Brushes.Transparent,
                            ResizeDirection = GridResizeDirection.Rows,
                            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                        };
                        grid.Children.Add(splitter);
                        Grid.SetRow(splitter, i * 2 + 1);
                        AddSplitterLine(grid, splitter, horizontal: false);
                        AttachCommit(splitter, split, children, horizontal: false);
                    }
                }
            }
        }
        return grid;
    }

    private void AddSplitterLine(Grid grid, GridSplitter splitter, bool horizontal)
    {
        var line = new Border
        {
            Background = _theme.Separator,
            IsHitTestVisible = false,
            Width = horizontal ? 1 : double.NaN,
            Height = horizontal ? double.NaN : 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        if (!horizontal)
        {
            line.HorizontalAlignment = HorizontalAlignment.Stretch;
            line.VerticalAlignment = VerticalAlignment.Center;
        }
        if (horizontal)
        {
            Grid.SetColumn(line, Grid.GetColumn(splitter));
            Grid.SetRowSpan(line, Math.Max(1, grid.RowDefinitions.Count));
        }
        else
        {
            Grid.SetRow(line, Grid.GetRow(splitter));
            Grid.SetColumnSpan(line, Math.Max(1, grid.ColumnDefinitions.Count));
        }
        grid.Children.Add(line);
    }

    private void AttachCommit(
        GridSplitter splitter,
        SplitLayoutNode split,
        List<Control> children,
        bool horizontal)
    {
        // GridSplitter 在释放时 Bounds 可能还没有完成下一轮布局；
        // Post 到下一 tick 读取最终像素宽高，否则会保存拖动前的旧权重。
        void Commit()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (split.Children.Count != children.Count) return;
                var weights = children
                    .Select(control => horizontal ? control.Bounds.Width : control.Bounds.Height)
                    .ToArray();
                if (weights.Any(value => !double.IsFinite(value) || value <= 0)) return;
                LayoutOperations.SetWeights(_page, split, weights);
                LayoutChanged?.Invoke(this, EventArgs.Empty);
                Debug($"[layout] splitter committed {split.Id} {string.Join('|', weights.Select(value => value.ToString("F1")))}");
            });
        }
        splitter.DragCompleted += (_, _) => Commit();
        splitter.PointerReleased += (_, _) => Commit();
    }

    public void SplitPanel(string panelId, SplitOrientation orientation)
    {
        LayoutOperations.Split(_page, panelId, orientation, _newPanelFactory());
        Rebuild();
    }

    /// <summary>关闭 panel：从布局树删除并让单孩子 split 自动折叠。</summary>
    private void ClosePanel(PanelLayoutNode panel, Control content)
    {
        _controls.Remove(panel.Id, out var cached);
        _factory.Dispose(panel, cached ?? content);
        Detach(content);
        _frames.Remove(panel.Id);
        LayoutOperations.Close(_page, panel.Id);
        if (_selectedPanelId == panel.Id) _selectedPanelId = null;
        Rebuild();
    }

    /// <summary>清空 panel 但保留槽位，作为拖放/组件添加目标。</summary>
    private void ClearPanel(PanelLayoutNode panel, Control content)
    {
        _controls.Remove(panel.Id, out var cached);
        _factory.Dispose(panel, cached ?? content);
        Detach(content);
        panel.Component = "empty";
        panel.Title = "空 Panel";
        panel.Collapsed = false;
        Rebuild();
        SelectPanel(panel.Id);
    }

    private void FloatPanel(PanelLayoutNode panel, Control content)
    {
        _controls.Remove(panel.Id, out var cached);
        var floating = cached ?? content;
        Detach(floating);
        var component = panel.Component;
        var title = panel.Title;
        // 源 panel 留成空槽，浮动卡片可拖回任意空 panel。
        panel.Component = "empty";
        panel.Title = "空 Panel";
        panel.Collapsed = false;
        Rebuild();
        SelectPanel(panel.Id);
        var floatingNode = new PanelLayoutNode
        {
            Id = Guid.NewGuid().ToString("N"),
            Component = component,
            Title = title,
        };
        _page.Floating.Add(floatingNode);
        var card = CreateFloatingCard(floatingNode, floating);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CloseFloatingCard(FloatingPanelCard card) =>
        RemoveFloatingCard(card, disposeContent: true);

    private void RemoveFloatingCard(FloatingPanelCard card, bool disposeContent)
    {
        _floatingLayer.Children.Remove(card);
        _floatingCards.Remove(card.NodeId);
        _page.Floating.RemoveAll(node => node.Id == card.NodeId);
        if (ReferenceEquals(_lastFloatingCard, card)) _lastFloatingCard = null;
        if (disposeContent)
        {
            _factory.Dispose(
                new PanelLayoutNode { Component = card.Component, Title = card.Title },
                card.PanelContent);
        }
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private FloatingPanelCard CreateFloatingCard(PanelLayoutNode node, Control content)
    {
        var card = new FloatingPanelCard(
            node.Id, node.Component, node.Title, content, _theme, _floatingLayer);
        card.CloseRequested += CloseFloatingCard;
        card.DropRequested += dropped => _ = TryDockFloatingCard(dropped);
        card.MoveToPageRequested += (source, pageId) =>
            FloatingMoveRequested?.Invoke(
                this,
                new FloatingMoveRequestedEventArgs(
                    source, source.Component, source.Title, pageId));
        card.SetMoveTargets(_moveTargets);
        card.Loaded += (_, _) => Debug(
            $"[layout] floating loaded pos={Canvas.GetLeft(card)},{Canvas.GetTop(card)} "
            + $"size={card.Bounds.Width:F0}x{card.Bounds.Height:F0} "
            + $"canvas={_floatingLayer.Bounds.Width:F0}x{_floatingLayer.Bounds.Height:F0} "
            + $"view={Bounds.Width:F0}x{Bounds.Height:F0}");
        _floatingCards[node.Id] = card;
        _floatingLayer.Children.Add(card);
        var left = Math.Max(8, (Bounds.Width - card.Width) / 2);
        var top = Math.Max(8, (Bounds.Height - card.Height) / 2);
        card.MoveTo(double.IsNaN(left) ? 80 : left, double.IsNaN(top) ? 80 : top);
        _lastFloatingCard = card;
        Debug($"[layout] floating added component={node.Component} children={_floatingLayer.Children.Count}");
        return card;
    }

    private void RestoreFloatingCards()
    {
        foreach (var node in _page.Floating.ToArray())
        {
            if (_floatingCards.ContainsKey(node.Id)) continue;
            var content = _factory.Create(node);
            CreateFloatingCard(node, content);
        }
    }

    private bool TryDockFloatingCard(FloatingPanelCard card)
    {
        var left = Canvas.GetLeft(card);
        var top = Canvas.GetTop(card);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;
        var center = new Point(left + card.Width / 2, top + card.Height / 2);
        var topLeft = this.PointToScreen(new Point(left, top));
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var screenRect = new PixelRect(
            topLeft,
            new PixelSize(
                (int)Math.Ceiling(card.Width * scaling),
                (int)Math.Ceiling(card.Height * scaling)));
        var target = FindEmptyForRect(screenRect) ?? FindEmptyAt(this.PointToScreen(center));
        Debug($"[layout] drop floating center={center} screen={screenRect} target={target?.Panel.Id ?? "none"}");
        if (target is null) return false;
        if (!target.View.DockFloating(target.Panel, card.Component, card.Title, card.PanelContent))
        {
            return false;
        }
        RemoveFloatingCard(card, disposeContent: false);
        return true;
    }
}


public sealed class FloatingMoveRequestedEventArgs : EventArgs
{
    public FloatingMoveRequestedEventArgs(
        object token,
        string component,
        string title,
        string targetPageId)
    {
        Token = token;
        Component = component;
        Title = title;
        TargetPageId = targetPageId;
    }

    public object Token { get; }
    public string Component { get; }
    public string Title { get; }
    public string TargetPageId { get; }
}
