using System.Text.Json;

namespace TqSdk.Desktop;

internal sealed class WorkspaceIndex
{
    public int SchemaVersion { get; set; } = 1;
    public string ActivePageId { get; set; } = "default";
    public List<WorkspacePageInfo> Pages { get; set; } = [];
}

internal sealed class WorkspacePageInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public long UpdatedAt { get; set; }
}

/// <summary>
/// 自定义页面索引与页面布局（PageLayout）存储。
/// 根目录：TQSDK_WORKSPACE_PATH，否则 XDG LocalAppData/tqsdk/board/workspaces。
/// index.json 记录页面列表；pages/&lt;id&gt;.layout.json 记录每页 PanelLayoutView 布局。
/// 损坏 index 会回退默认页并写日志，不会阻止启动。
/// </summary>
internal sealed class WorkspacePageStore
{

    private readonly string _root;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private WorkspaceIndex _index = new();
    private bool _loaded;

    public WorkspacePageStore(string? root = null)
    {
        _root = root
            ?? Environment.GetEnvironmentVariable("TQSDK_WORKSPACE_PATH")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "board",
                "workspaces");
    }

    public IReadOnlyList<WorkspacePageInfo> Pages => _index.Pages;
    public string ActivePageId => _index.ActivePageId;
    public string RootPath => _root;

    /// <summary>多视图共享同一个 store 时，只允许第一次真正读盘。</summary>
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_loaded) return;
        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_loaded) return;
            await LoadAsync(cancellationToken);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_root);
        var indexPath = Path.Combine(_root, "index.json");
        try
        {
            if (File.Exists(indexPath))
            {
                var json = await File.ReadAllTextAsync(indexPath, cancellationToken);
                _index = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.WorkspaceIndex) ?? new WorkspaceIndex();
            }
        }
        catch (Exception exception)
        {
            AppLog.Warn("Workspace", "index.json corrupt, reset to default page", exception);
            _index = new WorkspaceIndex();
        }

        _index.Pages.RemoveAll(page => string.IsNullOrWhiteSpace(page.Id));
        if (_index.Pages.Count == 0)
        {
            _index.Pages.Add(new WorkspacePageInfo
            {
                Id = "default",
                Name = "默认页面",
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
        }
        if (_index.Pages.All(page => page.Id != _index.ActivePageId))
        {
            _index.ActivePageId = _index.Pages[0].Id;
        }
        await SaveIndexAsync(cancellationToken);
        _loaded = true;
    }

    public async Task<string?> LoadLayoutAsync(string pageId, CancellationToken cancellationToken = default)
    {
        var path = PagePath(pageId);
        if (!File.Exists(path)) return null;
        return await File.ReadAllTextAsync(path, cancellationToken);
    }

    public async Task SaveLayoutAsync(
        string pageId,
        string layoutJson,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var path = PagePath(pageId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, layoutJson, cancellationToken);
            File.Move(temporary, path, overwrite: true);
            var page = _index.Pages.FirstOrDefault(item => item.Id == pageId);
            if (page is not null) page.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await SaveIndexCoreAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<WorkspacePageInfo> CreatePageAsync(
        string name,
        string? layoutJson = null,
        CancellationToken cancellationToken = default)
    {
        var page = new WorkspacePageInfo
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = string.IsNullOrWhiteSpace(name) ? $"页面 {_index.Pages.Count + 1}" : name.Trim(),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        _index.Pages.Add(page);
        _index.ActivePageId = page.Id;
        if (!string.IsNullOrWhiteSpace(layoutJson))
        {
            await SaveLayoutAsync(page.Id, layoutJson, cancellationToken);
        }
        else
        {
            await SaveIndexAsync(cancellationToken);
        }
        return page;
    }

    /// <summary>确保存在固定 id 的内置页面（例如策略工作台）；已存在时不覆盖用户布局。</summary>
    public async Task<WorkspacePageInfo> EnsurePageAsync(
        string id,
        string name,
        string layoutJson,
        CancellationToken cancellationToken = default)
    {
        var existing = _index.Pages.FirstOrDefault(item => item.Id == id);
        if (existing is not null) return existing;
        var page = new WorkspacePageInfo
        {
            Id = id,
            Name = name,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        _index.Pages.Add(page);
        _index.ActivePageId = page.Id;
        await SaveLayoutAsync(id, layoutJson, cancellationToken);
        return page;
    }

    public async Task RenamePageAsync(string pageId, string name, CancellationToken cancellationToken = default)
    {
        var page = _index.Pages.FirstOrDefault(item => item.Id == pageId);
        if (page is null || string.IsNullOrWhiteSpace(name)) return;
        page.Name = name.Trim();
        page.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await SaveIndexAsync(cancellationToken);
    }

    public async Task DeletePageAsync(string pageId, CancellationToken cancellationToken = default)
    {
        if (_index.Pages.Count <= 1) return;
        var page = _index.Pages.FirstOrDefault(item => item.Id == pageId);
        if (page is null) return;
        _index.Pages.Remove(page);
        _index.ActivePageId = _index.Pages[0].Id;
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var path = PagePath(pageId);
            if (File.Exists(path)) File.Delete(path);
            await SaveIndexCoreAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task MovePageAsync(string pageId, int delta, CancellationToken cancellationToken = default)
    {
        var from = _index.Pages.FindIndex(item => item.Id == pageId);
        if (from < 0 || delta == 0) return;
        var to = Math.Clamp(from + delta, 0, _index.Pages.Count - 1);
        if (to == from) return;
        var page = _index.Pages[from];
        _index.Pages.RemoveAt(from);
        _index.Pages.Insert(to, page);
        await SaveIndexAsync(cancellationToken);
    }

    public async Task SetActivePageAsync(string pageId, CancellationToken cancellationToken = default)
    {
        if (_index.Pages.All(page => page.Id != pageId)) return;
        _index.ActivePageId = pageId;
        await SaveIndexAsync(cancellationToken);
    }

    public string PagePath(string pageId) => Path.Combine(_root, "pages", $"{pageId}.layout.json");

    private async Task SaveIndexAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await SaveIndexCoreAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>调用方必须已持有 _writeGate；保证 index.json 临时文件不被并发覆盖。</summary>
    private async Task SaveIndexCoreAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        var indexPath = Path.Combine(_root, "index.json");
        var temporary = indexPath + ".tmp";
        var json = JsonSerializer.Serialize(_index, DesktopJsonContext.Default.WorkspaceIndex);
        await File.WriteAllTextAsync(temporary, json, cancellationToken);
        File.Move(temporary, indexPath, overwrite: true);
    }
}
