using Dock.Model.Avalonia.Json;
using Dock.Model.Core;

namespace TqSdk.WorkspaceSpike;

internal static class WorkspaceSpikeStore
{
    private static readonly AvaloniaDockSerializer Serializer = new();
    private const string Path = "/tmp/tqsdk_workspace_spike.json";

    public static void Save(IDock? layout)
    {
        if (layout is null) return;
        using var stream = File.Create(Path);
        Serializer.Save(stream, layout);
    }

    public static IDock? Load()
    {
        if (!File.Exists(Path)) return null;
        using var stream = File.OpenRead(Path);
        return Serializer.Load<IDock?>(stream);
    }
}
