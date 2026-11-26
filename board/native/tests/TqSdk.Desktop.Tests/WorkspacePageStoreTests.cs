namespace TqSdk.Desktop.Tests;

public sealed class WorkspacePageStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "tqsdk-workspace-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LoadCreatesDefaultPage()
    {
        var store = new WorkspacePageStore(_root);

        await store.LoadAsync();

        Assert.Single(store.Pages);
        Assert.Equal("default", store.ActivePageId);
        Assert.Equal("默认页面", store.Pages[0].Name);
        Assert.True(File.Exists(Path.Combine(_root, "index.json")));
    }

    [Fact]
    public async Task SaveAndLoadLayoutRoundTrips()
    {
        var store = new WorkspacePageStore(_root);
        await store.LoadAsync();
        const string layout = """{"root":"chart","version":1}""";

        await store.SaveLayoutAsync(store.ActivePageId, layout);
        var restored = await store.LoadLayoutAsync(store.ActivePageId);

        Assert.Equal(layout, restored);
        Assert.True(File.Exists(store.PagePath(store.ActivePageId)));
    }

    [Fact]
    public async Task CreateAndDeletePageKeepsAtLeastOne()
    {
        var store = new WorkspacePageStore(_root);
        await store.LoadAsync();

        var page = await store.CreatePageAsync("次页面", """{"root":"second"}""");
        Assert.Equal(2, store.Pages.Count);
        Assert.Equal(page.Id, store.ActivePageId);

        await store.DeletePageAsync(page.Id);
        Assert.Single(store.Pages);
        Assert.Equal("default", store.ActivePageId);
    }

    [Fact]
    public async Task MovePageReordersAndPersists()
    {
        var store = new WorkspacePageStore(_root);
        await store.LoadAsync();
        var second = await store.CreatePageAsync("第二页");
        var third = await store.CreatePageAsync("第三页");

        await store.MovePageAsync(third.Id, -1);

        Assert.Equal([store.Pages[0].Id, third.Id, second.Id], store.Pages.Select(page => page.Id));
        var reloaded = new WorkspacePageStore(_root);
        await reloaded.LoadAsync();
        Assert.Equal([store.Pages[0].Id, third.Id, second.Id], reloaded.Pages.Select(page => page.Id));
    }

    [Fact]
    public async Task ConcurrentLayoutAndReorderSavesKeepConsistentOrder()
    {
        var store = new WorkspacePageStore(_root);
        await store.LoadAsync();
        var second = await store.CreatePageAsync("第二页");

        for (var i = 0; i < 10; i++)
        {
            await Task.WhenAll(
                store.SaveLayoutAsync(i % 2 == 0 ? "default" : second.Id, $"{{\"i\":{i}}}"),
                store.MovePageAsync("default", i % 2 == 0 ? 1 : -1));
        }

        var reloaded = new WorkspacePageStore(_root);
        await reloaded.LoadAsync();
        Assert.Equal(2, reloaded.Pages.Count);
        Assert.Equal(store.Pages.Select(page => page.Id), reloaded.Pages.Select(page => page.Id));
    }

    [Fact]
    public async Task RenamePageUpdatesIndex()
    {
        var store = new WorkspacePageStore(_root);
        await store.LoadAsync();

        await store.RenamePageAsync(store.ActivePageId, "主交易页");

        Assert.Equal("主交易页", store.Pages[0].Name);
        var reloaded = new WorkspacePageStore(_root);
        await reloaded.LoadAsync();
        Assert.Equal("主交易页", reloaded.Pages[0].Name);
    }

    [Fact]
    public async Task CorruptIndexFallsBackToDefault()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "index.json"), "{not-json");
        var store = new WorkspacePageStore(_root);

        await store.LoadAsync();

        Assert.Single(store.Pages);
        Assert.Equal("default", store.ActivePageId);
    }

    [Fact]
    public async Task MissingLayoutReturnsNull()
    {
        var store = new WorkspacePageStore(_root);
        await store.LoadAsync();

        var layout = await store.LoadLayoutAsync(store.ActivePageId);

        Assert.Null(layout);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
