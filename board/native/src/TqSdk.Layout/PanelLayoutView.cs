using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace TqSdk.Layout;

/// <summary>组件工厂：布局模型只描述“哪个 panel 放什么组件”，控件由宿主提供。</summary>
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

    public PanelLayoutView(
        PageLayout page,
        IPanelComponentFactory factory,
        Func<PanelLayoutNode> newPanelFactory)
    {
        _page = page;
        _factory = factory;
        _newPanelFactory = newPanelFactory;
        Rebuild();
    }

    public event EventHandler? LayoutChanged;

    public void Rebuild()
    {
        Content = null;
        Content = _page.Root is null
            ? new TextBlock
            {
                Text = "页面为空；右键 panel 或添加组件。",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray,
            }
            : BuildNode(_page.Root);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private Control BuildNode(LayoutNode node) => node switch
    {
        PanelLayoutNode panel => BuildPanel(panel),
        SplitLayoutNode split => BuildSplit(split),
        _ => new Border(),
    };

    private Control BuildPanel(PanelLayoutNode panel)
    {
        if (!_controls.TryGetValue(panel.Id, out var content))
        {
            content = _factory.Create(panel);
            _controls[panel.Id] = content;
        }
        var frame = new Border
        {
            BorderBrush = Brushes.DimGray,
            BorderThickness = new Thickness(1),
            Background = Brushes.Transparent,
            Child = BuildPanelContent(panel, content),
        };
        return frame;
    }

    private Control BuildPanelContent(PanelLayoutNode panel, Control content)
    {
        var title = new TextBlock
        {
            Text = panel.Title,
            Foreground = Brushes.Gainsboro,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        var floatButton = ToolButton("↗", "浮动", () => FloatPanel(panel, content));
        var closeButton = ToolButton("×", "关闭", () => ClosePanel(panel, content));
        var header = new Grid
        {
            Height = 24,
            Background = Brushes.DimGray,
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            Children = { title, floatButton, closeButton },
        };
        Grid.SetColumn(floatButton, 1);
        Grid.SetColumn(closeButton, 2);

        var menu = new ContextMenu();
        var splitRight = new MenuItem { Header = "向右切分" };
        splitRight.Click += (_, _) => Split(panel, SplitOrientation.Horizontal);
        var splitDown = new MenuItem { Header = "向下切分" };
        splitDown.Click += (_, _) => Split(panel, SplitOrientation.Vertical);
        var floatItem = new MenuItem { Header = "浮动" };
        floatItem.Click += (_, _) => FloatPanel(panel, content);
        var closeItem = new MenuItem { Header = "关闭" };
        closeItem.Click += (_, _) => ClosePanel(panel, content);
        menu.Items.Add(splitRight);
        menu.Items.Add(splitDown);
        menu.Items.Add(new Separator());
        menu.Items.Add(floatItem);
        menu.Items.Add(closeItem);
        header.ContextMenu = menu;

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("24,*"),
            Children = { header, content },
        };
        Grid.SetRow(content, 1);
        return root;
    }

    private static Button ToolButton(string label, string tip, Action action)
    {
        var button = new Button
        {
            Content = label,
            Width = 24,
            Height = 20,
            Padding = new Thickness(0),
            FontSize = 10,
            Background = Brushes.Transparent,
            Foreground = Brushes.Gainsboro,
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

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
            if (horizontal)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Math.Max(0.01, child.Weight), GridUnitType.Star)));
                grid.Children.Add(childControl);
                Grid.SetColumn(childControl, i * 2);
                if (i < split.Children.Count - 1)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(4)));
                    var splitter = new GridSplitter
                    {
                        Width = 4,
                        Background = Brushes.DimGray,
                        ResizeDirection = GridResizeDirection.Columns,
                        ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                    };
                    grid.Children.Add(splitter);
                    Grid.SetColumn(splitter, i * 2 + 1);
                    AttachCommit(splitter, split, children);
                }
            }
            else
            {
                grid.RowDefinitions.Add(new RowDefinition(new GridLength(Math.Max(0.01, child.Weight), GridUnitType.Star)));
                grid.Children.Add(childControl);
                Grid.SetRow(childControl, i * 2);
                if (i < split.Children.Count - 1)
                {
                    grid.RowDefinitions.Add(new RowDefinition(new GridLength(4)));
                    var splitter = new GridSplitter
                    {
                        Height = 4,
                        Background = Brushes.DimGray,
                        ResizeDirection = GridResizeDirection.Rows,
                        ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                    };
                    grid.Children.Add(splitter);
                    Grid.SetRow(splitter, i * 2 + 1);
                    AttachCommit(splitter, split, children);
                }
            }
        }
        return grid;
    }

    private void AttachCommit(GridSplitter splitter, SplitLayoutNode split, List<Control> children)
    {
        splitter.PointerReleased += (_, _) =>
        {
            var weights = split.Children.Count == children.Count
                ? children
                    .Select(control => split.Orientation == SplitOrientation.Horizontal
                        ? control.Bounds.Width
                        : control.Bounds.Height)
                    .ToArray()
                : [];
            if (weights.Length == split.Children.Count)
            {
                LayoutOperations.SetWeights(_page, split, weights);
                LayoutChanged?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    private void Split(PanelLayoutNode panel, SplitOrientation orientation)
    {
        LayoutOperations.Split(_page, panel.Id, orientation, _newPanelFactory());
        Rebuild();
    }

    private void ClosePanel(PanelLayoutNode panel, Control content)
    {
        if (!LayoutOperations.Close(_page, panel.Id)) return;
        _controls.Remove(panel.Id, out var cached);
        _factory.Dispose(panel, cached ?? content);
        Rebuild();
    }

    private void FloatPanel(PanelLayoutNode panel, Control content)
    {
        _page.Floating.Add(panel);
        LayoutOperations.Close(_page, panel.Id);
        _controls.Remove(panel.Id, out var cached);
        var window = new Window
        {
            Title = panel.Title,
            Width = 420,
            Height = 320,
            Content = cached ?? content,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        window.Closed += (_, _) =>
        {
            _page.Floating.Remove(panel);
            _factory.Dispose(panel, cached ?? content);
            LayoutChanged?.Invoke(this, EventArgs.Empty);
        };
        window.Show();
        Rebuild();
    }
}
