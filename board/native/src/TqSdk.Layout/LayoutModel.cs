using System.Text.Json;
using System.Text.Json.Serialization;

namespace TqSdk.Layout;

public enum SplitOrientation
{
    /// <summary>左右排列（列）。</summary>
    Horizontal,

    /// <summary>上下排列（行）。</summary>
    Vertical,
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(PanelLayoutNode), "panel")]
[JsonDerivedType(typeof(SplitLayoutNode), "split")]
public abstract class LayoutNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
}

/// <summary>叶子 panel；Component 是组件类型键，不直接持有 UI 控件。</summary>
public sealed class PanelLayoutNode : LayoutNode
{
    public string Component { get; set; } = "chart";
    public string Title { get; set; } = "图表";
    public bool Collapsed { get; set; }
}

public sealed class SplitLayoutNode : LayoutNode
{
    public SplitOrientation Orientation { get; set; } = SplitOrientation.Horizontal;
    public bool Collapsed { get; set; }
    public List<LayoutChild> Children { get; set; } = [];
}

public sealed class LayoutChild
{
    public LayoutNode Node { get; set; } = new PanelLayoutNode();
    public double Weight { get; set; } = 1;
}

public sealed class PageLayout
{
    public string Id { get; set; } = "default";
    public string Name { get; set; } = "默认页面";
    public LayoutNode? Root { get; set; }
    public List<PanelLayoutNode> Floating { get; set; } = [];

    public IEnumerable<PanelLayoutNode> Panels() => Walk(Root).OfType<PanelLayoutNode>();

    public PanelLayoutNode? FindPanel(string id) =>
        Panels().FirstOrDefault(panel => panel.Id == id);

    public LayoutNode? FindNode(string id) =>
        Walk(Root).FirstOrDefault(node => node.Id == id);

    public static IEnumerable<LayoutNode> Walk(LayoutNode? node)
    {
        if (node is null) yield break;
        yield return node;
        if (node is not SplitLayoutNode split) yield break;
        foreach (var child in split.Children)
        {
            foreach (var descendant in Walk(child.Node)) yield return descendant;
        }
    }

    public static PageLayout? FromJson(string json) =>
        JsonSerializer.Deserialize<PageLayout>(json, JsonOptions);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = LayoutJsonContext.Default,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// 纯模型操作：切分、关闭、权重归一化。UI 控件不进入模型，保证可序列化和可测试。
/// </summary>
public static class LayoutOperations
{
    public static PanelLayoutNode Split(
        PageLayout page,
        string targetPanelId,
        SplitOrientation orientation,
        PanelLayoutNode newPanel,
        double newWeight = 0.35)
    {
        ArgumentNullException.ThrowIfNull(page);
        var target = page.FindPanel(targetPanelId)
            ?? throw new InvalidOperationException($"panel not found: {targetPanelId}");
        var split = new SplitLayoutNode
        {
            Orientation = orientation,
            Children =
            {
                new LayoutChild { Node = target, Weight = 1 - Math.Clamp(newWeight, 0.1, 0.9) },
                new LayoutChild { Node = newPanel, Weight = Math.Clamp(newWeight, 0.1, 0.9) },
            },
        };
        if (ReferenceEquals(page.Root, target))
        {
            page.Root = split;
        }
        else if (FindParent(page.Root, target) is { } parent)
        {
            var child = parent.Children.First(item => ReferenceEquals(item.Node, target));
            child.Node = split;
        }
        else
        {
            throw new InvalidOperationException("panel parent not found");
        }
        return newPanel;
    }

    public static bool Close(PageLayout page, string panelId)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Root is null) return false;
        if (ReferenceEquals(page.Root, page.FindPanel(panelId)))
        {
            page.Root = null;
            return true;
        }
        if (FindParent(page.Root, page.FindPanel(panelId)) is not { } parent) return false;
        var child = parent.Children.FirstOrDefault(item => item.Node.Id == panelId);
        if (child is null) return false;
        parent.Children.Remove(child);
        if (parent.Children.Count == 1)
        {
            // 单孩子 split 退化为孩子本身；上移一层替换父节点。
            var only = parent.Children[0].Node;
            if (ReferenceEquals(page.Root, parent))
            {
                page.Root = only;
            }
            else if (FindParent(page.Root, parent) is { } grand)
            {
                grand.Children.First(item => ReferenceEquals(item.Node, parent)).Node = only;
            }
        }
        return true;
    }

    public static SplitLayoutNode? FindParent(LayoutNode? root, LayoutNode? target)
    {
        if (root is not SplitLayoutNode split || target is null) return null;
        foreach (var child in split.Children)
        {
            if (ReferenceEquals(child.Node, target)) return split;
            if (FindParent(child.Node, target) is { } nested) return nested;
        }
        return null;
    }

    public static void Normalize(SplitLayoutNode split)
    {
        if (split.Children.Count == 0) return;
        var total = split.Children.Sum(child => Math.Max(0.01, child.Weight));
        foreach (var child in split.Children)
        {
            child.Weight = Math.Max(0.01, child.Weight) / total;
        }
    }

    public static void SetWeights(PageLayout page, SplitLayoutNode split, IReadOnlyList<double> weights)
    {
        if (split.Children.Count != weights.Count) return;
        for (var i = 0; i < weights.Count; i++)
        {
            split.Children[i].Weight = Math.Max(0.01, weights[i]);
        }
        Normalize(split);
    }
}
