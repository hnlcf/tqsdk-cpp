using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using TqSdk.Indicator.Contracts;
using TqSdk.Strategy.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.StrategyHost;

internal sealed record LoadedStrategy(
    string AssemblyPath,
    Type PluginType,
    StrategyDescriptor Descriptor,
    bool IsBuiltin);

internal sealed class StrategyCatalog
{
    private static readonly string[] Reserved =
    [
        "TqSdk.Strategy.Contracts.dll",
        "TqSdk.StrategyHost.dll",
        "TqSdk.StrategyHost",
        "TqSdk.Indicator.Contracts.dll",
    ];

    private readonly Dictionary<string, LoadedStrategy> _strategies =
        new(StringComparer.Ordinal);
    private readonly List<string> _errors = [];

    public IReadOnlyCollection<LoadedStrategy> Strategies => _strategies.Values;
    public IReadOnlyList<string> Errors => _errors;

    public StrategyDescriptor[] Descriptors =>
        _strategies.Values.Select(item => item.Descriptor).ToArray();

    public static StrategyCatalog Load(
        string builtinDirectory,
        string? userDirectory,
        PluginTrustPolicy? trust = null)
    {
        var catalog = new StrategyCatalog();
        trust ??= new PluginTrustPolicy();
        // 用户插件可能依赖 host 目录里随包分发的程序集（例如 F# 策略的
        // FSharp.Core）；deps.json 不包含这些动态依赖时，从 host 目录解析。
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (var directory in new[] { userDirectory, AppContext.BaseDirectory })
            {
                if (string.IsNullOrWhiteSpace(directory)) continue;
                var candidate = Path.Combine(directory, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return context.LoadFromAssemblyPath(candidate);
                }
            }
            return null;
        };
        var builtin = Path.Combine(builtinDirectory, "TqSdk.Strategies.BuiltIn.dll");
        if (File.Exists(builtin))
        {
            catalog.LoadAssembly(builtin, isBuiltin: true, manifest: null);
        }
        else
        {
            catalog._errors.Add($"{builtin}: built-in strategy assembly not found");
        }
        if (!string.IsNullOrWhiteSpace(userDirectory) && Directory.Exists(userDirectory))
        {
            foreach (var path in Directory
                         .EnumerateFiles(userDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                if (Reserved.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                var decision = trust.Check(path);
                if (!decision.Allowed)
                {
                    catalog._errors.Add(
                        $"{path}: plugin trust rejected: {decision.Error ?? "denied"}");
                    continue;
                }
                catalog.LoadAssembly(path, isBuiltin: false, decision.Manifest);
            }
        }
        return catalog;
    }

    public IStrategyPlugin? Create(string pluginId)
    {
        if (!_strategies.TryGetValue(pluginId, out var loaded)) return null;
        return Activator.CreateInstance(loaded.PluginType) as IStrategyPlugin;
    }

    private void LoadAssembly(
        string path,
        bool isBuiltin,
        IndicatorPluginManifest? manifest)
    {
        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path));
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsAbstract
                    || !typeof(IStrategyPlugin).IsAssignableFrom(type)
                    || type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }
                IStrategyPlugin? plugin;
                try
                {
                    plugin = (IStrategyPlugin?)Activator.CreateInstance(type);
                }
                catch (Exception exception)
                {
                    _errors.Add($"{type.FullName}: {exception}");
                    continue;
                }
                if (plugin is null) continue;
                var descriptor = plugin.Descriptor;
                if (!StrategyApi.IsCompatible(descriptor))
                {
                    _errors.Add($"{type.FullName}: incompatible strategy descriptor");
                    continue;
                }
                if (manifest is not null
                    && !string.Equals(manifest.PluginId, descriptor.Id, StringComparison.Ordinal))
                {
                    _errors.Add(
                        $"{type.FullName}: manifest id {manifest.PluginId} "
                        + $"does not match {descriptor.Id}");
                    continue;
                }
                if (_strategies.ContainsKey(descriptor.Id))
                {
                    _errors.Add($"{type.FullName}: duplicate strategy id {descriptor.Id}");
                    continue;
                }
                _strategies[descriptor.Id] = new LoadedStrategy(
                    path, type, descriptor, isBuiltin);
            }
        }
        catch (ReflectionTypeLoadException exception)
        {
            _errors.Add(
                $"{path}: " + string.Join(
                    "; ",
                    exception.LoaderExceptions
                        .Where(item => item is not null)
                        .Select(item => item!.Message)
                        .Distinct(StringComparer.Ordinal)
                        .Take(4)));
        }
        catch (Exception exception)
        {
            _errors.Add($"{path}: {exception}");
        }
    }
}

internal sealed record HostOptions(
    TipEndpoint Endpoint,
    string Token,
    string UserStrategyDirectory);

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        HostOptions options;
        try
        {
            options = ParseOptions(args);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[strategy-host] {exception.Message}");
            PrintUsage();
            return 2;
        }

        var trust = PluginTrustPolicy.Load();
        var catalog = StrategyCatalog.Load(
            AppContext.BaseDirectory,
            options.UserStrategyDirectory,
            trust);
        foreach (var error in catalog.Errors)
        {
            Console.Error.WriteLine($"[strategy-host] strategy load failed {error}");
        }
        Console.Error.WriteLine(
            $"[strategy-host] strategies={catalog.Strategies.Count} errors={catalog.Errors.Count} "
            + $"user={options.UserStrategyDirectory} trust={PluginTrustPolicy.DefaultPath} "
            + $"allowUnsigned={trust.AllowUnsigned}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        try
        {
            await RunAsync(options, catalog, cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[strategy-host] fatal: {exception}");
            return 1;
        }
    }

    private static async Task RunAsync(
        HostOptions options,
        StrategyCatalog catalog,
        CancellationToken cancellationToken)
    {
        await using var listener = TipTransport.Listen(options.Endpoint);
        Console.Out.WriteLine($"READY {options.Endpoint.TransportName} {options.Endpoint.Address}");
        Console.Out.Flush();
        while (!cancellationToken.IsCancellationRequested)
        {
            TipConnection connection;
            try
            {
                connection = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            await using (connection)
            {
                await HandleClientAsync(
                    connection.Stream, options.Token, catalog, cancellationToken);
            }
        }
    }

    private static async Task HandleClientAsync(
        Stream stream,
        string token,
        StrategyCatalog catalog,
        CancellationToken cancellationToken)
    {
        var active = new Dictionary<string, IStrategyPlugin>(StringComparer.Ordinal);
        var authenticated = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var (kind, request, payload) = await TipCodec
                    .ReadAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
                if (kind != TipKind.Request)
                {
                    await WriteErrorAsync(stream, request, "BAD_REQUEST", "expected request", cancellationToken);
                    continue;
                }
                if (string.Equals(request.Op, StrategyOps.Hello, StringComparison.Ordinal))
                {
                    if (!string.Equals(request.Token, token, StringComparison.Ordinal))
                    {
                        await WriteErrorAsync(stream, request, "UNAUTHORIZED", "invalid host token", cancellationToken);
                        return;
                    }
                    authenticated = true;
                    await WriteAsync(
                        stream, request, ReadOnlyMemory<byte>.Empty, cancellationToken,
                        header =>
                        {
                            header.ProtocolVersion = TipCodec.Version;
                            header.ApiVersion = StrategyApi.Version;
                            header.HostVersion = typeof(Program).Assembly.GetName().Version?.ToString();
                        });
                    continue;
                }
                if (!authenticated)
                {
                    await WriteErrorAsync(stream, request, "UNAUTHORIZED", "hello required", cancellationToken);
                    return;
                }
                if (string.Equals(request.Op, StrategyOps.List, StringComparison.Ordinal))
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(
                        catalog.Descriptors,
                        StrategyJsonContext.Default.StrategyDescriptorArray);
                    await WriteAsync(stream, request, bytes, cancellationToken);
                    continue;
                }
                if (string.Equals(request.Op, StrategyOps.Start, StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(request.PluginId)
                        || catalog.Create(request.PluginId) is not { } plugin)
                    {
                        await WriteErrorAsync(stream, request, "NOT_FOUND", "strategy not found", cancellationToken);
                        continue;
                    }
                    var parameters = payload.Length == 0
                        ? new Dictionary<string, double>()
                        : JsonSerializer.Deserialize(
                              payload,
                              StrategyJsonContext.Default.DictionaryStringDouble)
                          ?? new Dictionary<string, double>();
                    plugin.Start(parameters);
                    active[request.PluginId] = plugin;
                    await WriteAsync(stream, request, ReadOnlyMemory<byte>.Empty, cancellationToken);
                    continue;
                }
                if (string.Equals(request.Op, StrategyOps.Event, StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(request.PluginId)
                        || !active.TryGetValue(request.PluginId, out var plugin))
                    {
                        await WriteErrorAsync(stream, request, "NOT_FOUND", "strategy not started", cancellationToken);
                        continue;
                    }
                    var value = JsonSerializer.Deserialize(
                        payload,
                        StrategyJsonContext.Default.StrategyEvent);
                    if (value is null)
                    {
                        await WriteErrorAsync(stream, request, "BAD_REQUEST", "invalid strategy event", cancellationToken);
                        continue;
                    }
                    StrategyDecision decision;
                    try
                    {
                        decision = plugin.OnEvent(value, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        await WriteErrorAsync(stream, request, "STRATEGY_ERROR", exception.Message, cancellationToken);
                        continue;
                    }
                    var response = JsonSerializer.SerializeToUtf8Bytes(
                        decision,
                        StrategyJsonContext.Default.StrategyDecision);
                    await WriteAsync(stream, request, response, cancellationToken);
                    continue;
                }
                if (string.Equals(request.Op, StrategyOps.Stop, StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(request.PluginId)
                        && active.Remove(request.PluginId, out var plugin))
                    {
                        plugin.Stop();
                    }
                    await WriteAsync(stream, request, ReadOnlyMemory<byte>.Empty, cancellationToken);
                    continue;
                }
                if (string.Equals(request.Op, StrategyOps.Shutdown, StringComparison.Ordinal))
                {
                    foreach (var plugin in active.Values) plugin.Stop();
                    await WriteAsync(stream, request, ReadOnlyMemory<byte>.Empty, cancellationToken);
                    return;
                }
                await WriteErrorAsync(stream, request, "BAD_REQUEST", "unknown op", cancellationToken);
            }
        }
        catch (EndOfStreamException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (var plugin in active.Values)
            {
                try
                {
                    plugin.Stop();
                }
                catch
                {
                    // Best effort on disconnect.
                }
            }
        }
    }

    private static Task WriteAsync(
        Stream stream,
        TipHeader request,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken,
        Action<TipHeader>? configure = null)
    {
        var response = new TipHeader
        {
            Op = request.Op,
            RequestId = request.RequestId,
            PluginId = request.PluginId,
        };
        configure?.Invoke(response);
        return TipCodec.WriteAsync(
            stream, TipKind.Response, response, payload, cancellationToken);
    }

    private static Task WriteErrorAsync(
        Stream stream,
        TipHeader request,
        string code,
        string message,
        CancellationToken cancellationToken) =>
        WriteAsync(
            stream,
            request,
            ReadOnlyMemory<byte>.Empty,
            cancellationToken,
            response =>
            {
                response.ErrorCode = code;
                response.ErrorMessage = message;
            });

    private static HostOptions ParseOptions(string[] args)
    {
        var endpoint = TipEndpoint.CreateDefault("tqsdk-strategy-host");
        var token = Guid.NewGuid().ToString("N");
        var userDirectory = Environment.GetEnvironmentVariable("TQSDK_STRATEGY_PLUGINS")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "plugins",
                "strategies");
        string? transport = null;
        string? address = null;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--transport":
                    transport = RequireValue(args, ref index);
                    break;
                case "--endpoint":
                case "--socket":
                    address = RequireValue(args, ref index);
                    transport ??= "unix";
                    break;
                case "--pipe":
                    address = RequireValue(args, ref index);
                    transport = "pipe";
                    break;
                case "--token":
                    token = RequireValue(args, ref index);
                    break;
                case "--plugins":
                    userDirectory = RequireValue(args, ref index);
                    break;
                case "-h":
                case "--help":
                    PrintUsage();
                    Environment.Exit(0);
                    break;
                default:
                    throw new ArgumentException($"unknown argument {args[index]}");
            }
        }
        if (address is not null)
        {
            transport ??= OperatingSystem.IsWindows() ? "pipe" : "unix";
            endpoint = TipEndpoint.Parse(transport, address);
        }
        return new HostOptions(endpoint, token, userDirectory);
    }

    private static string RequireValue(string[] args, ref int index)
    {
        if (++index >= args.Length) throw new ArgumentException($"missing value for {args[index - 1]}");
        return args[index];
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine(
            "TqSdk.StrategyHost --transport unix|pipe --endpoint <path|name> "
            + "--token <token> [--plugins <dir>]");
    }
}
