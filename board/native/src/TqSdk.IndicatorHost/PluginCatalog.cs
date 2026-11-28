using System.Reflection;
using System.Runtime.Loader;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost;

internal sealed record LoadedPlugin(
    string AssemblyPath,
    IIndicatorPlugin Plugin,
    IndicatorDescriptor Descriptor,
    bool IsBuiltin,
    PluginLoadContext Context);

internal sealed record PluginLoadError(string Path, string Message);

internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly string ContractAssemblyName =
        typeof(IIndicatorPlugin).Assembly.GetName().Name!;
    private readonly string _primaryDirectory;
    private readonly string _fallbackDirectory;

    public PluginLoadContext(string name, string primaryDirectory, string fallbackDirectory)
        : base(name, isCollectible: true)
    {
        _primaryDirectory = primaryDirectory;
        _fallbackDirectory = fallbackDirectory;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, ContractAssemblyName, StringComparison.Ordinal))
        {
            // 契约类型必须与 host 默认上下文是同一份。
            return null;
        }
        var path = Resolve(assemblyName.Name);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    private string? Resolve(string? simpleName)
    {
        if (string.IsNullOrWhiteSpace(simpleName)) return null;
        var fileName = simpleName + ".dll";
        var primary = Path.Combine(_primaryDirectory, fileName);
        if (File.Exists(primary)) return primary;
        var fallback = Path.Combine(_fallbackDirectory, fileName);
        return File.Exists(fallback) ? fallback : null;
    }
}

internal sealed class PluginCatalog
{
    private static readonly string[] ReservedAssemblies =
    [
        "TqSdk.Indicator.Contracts.dll",
        "TqSdk.Indicators.BuiltIn.dll",
        "TqSdk.Indicators.dll",
        "FSharp.Core.dll",
        "TqSdk.IndicatorHost.dll",
        "TqSdk.IndicatorHost",
    ];

    private readonly Dictionary<string, LoadedPlugin> _byId =
        new(StringComparer.Ordinal);
    private readonly List<PluginLoadError> _errors = [];
    private string? _userDirectory;
    private PluginTrustSettings _trust = new();

    public IReadOnlyCollection<LoadedPlugin> Plugins => _byId.Values;
    public IReadOnlyList<PluginLoadError> Errors => _errors;
    public IndicatorDescriptor[] Descriptors =>
        _byId.Values.Select(plugin => plugin.Descriptor).ToArray();

    public static PluginCatalog Load(
        string builtinDirectory,
        string? userDirectory,
        PluginTrustSettings? trust = null)
    {
        var catalog = new PluginCatalog
        {
            _userDirectory = userDirectory,
            _trust = trust ?? new PluginTrustSettings(),
        };
        var builtinPath = Path.Combine(builtinDirectory, "TqSdk.Indicators.BuiltIn.dll");
        if (File.Exists(builtinPath))
        {
            catalog.LoadAssembly(builtinPath, builtinDirectory, builtinDirectory, isBuiltin: true);
        }
        else
        {
            catalog._errors.Add(new PluginLoadError(
                builtinPath,
                "built-in indicator assembly not found"));
        }

        if (!string.IsNullOrWhiteSpace(userDirectory) && Directory.Exists(userDirectory))
        {
            foreach (var path in Directory
                         .EnumerateFiles(userDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                if (ReservedAssemblies.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                var decision = catalog._trust.Check(path);
                if (!decision.Allowed)
                {
                    catalog._errors.Add(new PluginLoadError(
                        path,
                        decision.Error ?? "plugin rejected by trust policy"));
                    continue;
                }
                catalog.LoadAssembly(
                    path,
                    userDirectory,
                    builtinDirectory,
                    isBuiltin: false,
                    decision.Manifest);
            }
        }
        return catalog;
    }

    public IIndicatorPlugin? Find(string pluginId) =>
        _byId.TryGetValue(pluginId, out var loaded) ? loaded.Plugin : null;

    public bool TryRemoveUserPlugin(string pluginId, out string? path, out string? error)
    {
        path = null;
        error = null;
        if (!_byId.TryGetValue(pluginId, out var loaded))
        {
            error = "plugin not found";
            return false;
        }
        if (loaded.IsBuiltin)
        {
            error = "built-in plugins cannot be removed";
            return false;
        }
        if (string.IsNullOrWhiteSpace(_userDirectory))
        {
            error = "user plugin directory is not configured";
            return false;
        }
        var fullPath = Path.GetFullPath(loaded.AssemblyPath);
        var root = Path.GetFullPath(_userDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullPath.StartsWith(root, comparison))
        {
            error = "plugin is outside the user plugin directory";
            return false;
        }
        var context = loaded.Context;
        _byId.Remove(pluginId);
        loaded = null;
        context.Unload();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        TryDelete(fullPath);
        TryDelete(Path.ChangeExtension(fullPath, ".pdb"));
        TryDelete(IndicatorPluginManifest.PathForDll(fullPath));
        path = fullPath;
        return true;
    }

    private static void TryDelete(string path)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 11)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 11)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
            catch
            {
                return;
            }
        }
    }

    private void LoadAssembly(
        string path,
        string pluginDirectory,
        string fallbackDirectory,
        bool isBuiltin,
        IndicatorPluginManifest? manifest = null)
    {
        try
        {
            var context = new PluginLoadContext(
                "indicator:" + Path.GetFileNameWithoutExtension(path),
                pluginDirectory,
                fallbackDirectory);
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(path));
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsAbstract
                    || !typeof(IIndicatorPlugin).IsAssignableFrom(type)
                    || type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }
                var plugin = (IIndicatorPlugin?)Activator.CreateInstance(type);
                if (plugin is null) continue;
                var descriptor = plugin.Descriptor;
                var validation = Validate(descriptor);
                if (validation is not null)
                {
                    _errors.Add(new PluginLoadError(path, $"{type.FullName}: {validation}"));
                    continue;
                }
                if (manifest is not null
                    && !string.Equals(manifest.PluginId, descriptor.Id, StringComparison.Ordinal))
                {
                    _errors.Add(new PluginLoadError(
                        path,
                        $"{type.FullName}: manifest id {manifest.PluginId} does not match {descriptor.Id}"));
                    continue;
                }
                if (_byId.ContainsKey(descriptor.Id))
                {
                    _errors.Add(new PluginLoadError(
                        path,
                        $"{type.FullName}: duplicate plugin id {descriptor.Id}"));
                    continue;
                }
                _byId.Add(descriptor.Id, new LoadedPlugin(
                    path, plugin, descriptor, isBuiltin, context));
            }
        }
        catch (ReflectionTypeLoadException exception)
        {
            var message = string.Join(
                "; ",
                exception.LoaderExceptions
                    .Where(item => item is not null)
                    .Select(item => item!.Message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(4));
            _errors.Add(new PluginLoadError(path, message.Length > 0 ? message : exception.Message));
        }
        catch (Exception exception)
        {
            _errors.Add(new PluginLoadError(path, exception.Message));
        }
    }

    private static string? Validate(IndicatorDescriptor descriptor)
    {
        if (!IndicatorApi.IsCompatible(descriptor))
        {
            return "incompatible descriptor or API version";
        }
        if (descriptor.Parameters.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count()
            != descriptor.Parameters.Length)
        {
            return "duplicate parameter id";
        }
        if (descriptor.Outputs.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count()
            != descriptor.Outputs.Length)
        {
            return "duplicate output id";
        }
        if (descriptor.Outputs.Any(item =>
                string.IsNullOrWhiteSpace(item.Id)
                || string.IsNullOrWhiteSpace(item.Title)
                || string.IsNullOrWhiteSpace(item.Pane)
                || item.Channels <= 0))
        {
            return "invalid output descriptor";
        }
        var subPanes = descriptor.Outputs
            .Select(item => item.Pane)
            .Where(pane => !string.Equals(pane, "main", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (subPanes > IndicatorApi.MaxSubPanes)
        {
            return "too many sub panes";
        }
        return null;
    }
}
