using Avalonia;
using Dock.Model.Avalonia.Json;
using Dock.Model.Core;

namespace TqSdk.WorkspaceSpike;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--selftest", StringComparer.Ordinal))
        {
            RunSelfTest();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static void RunSelfTest()
    {
        var factory = new WorkspaceSpikeFactory();
        var layout = factory.CreateLayout();
        factory.InitLayout(layout);
        var serializer = new AvaloniaDockSerializer();
        var json = serializer.Serialize(layout);
        var restored = serializer.Deserialize<IDock?>(json);
        if (restored is null) throw new InvalidOperationException("layout restore returned null");
        factory.InitLayout(restored);
        var ids = CollectIds(restored).ToArray();
        if (!ids.Contains("watchlist") || !ids.Contains("order-ticket") || !ids.Contains("charts"))
        {
            throw new InvalidOperationException("restored layout is missing expected widgets");
        }
        Console.WriteLine($"workspace_selftest_ok widgets={ids.Length} bytes={json.Length}");
    }

    private static IEnumerable<string> CollectIds(IDockable dockable)
    {
        if (!string.IsNullOrEmpty(dockable.Id)) yield return dockable.Id;
        if (dockable is not IDock dock || dock.VisibleDockables is null) yield break;
        foreach (var child in dock.VisibleDockables)
        {
            foreach (var id in CollectIds(child))
            {
                yield return id;
            }
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
