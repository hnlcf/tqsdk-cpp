using System.Text;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost;

internal sealed record HostOptions(
    TipEndpoint Endpoint,
    string Token,
    string UserPluginDirectory,
    string TrustPath);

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
            Console.Error.WriteLine($"[indicator-host] {exception.Message}");
            PrintUsage();
            return 2;
        }

        var builtinDirectory = AppContext.BaseDirectory;
        var trust = PluginTrustSettings.Load(options.TrustPath);
        var catalog = PluginCatalog.Load(
            builtinDirectory,
            options.UserPluginDirectory,
            trust);
        foreach (var error in catalog.Errors)
        {
            Console.Error.WriteLine(
                $"[indicator-host] plugin load failed {error.Path}: {error.Message}");
        }
        Console.Error.WriteLine(
            $"[indicator-host] plugins={catalog.Plugins.Count} errors={catalog.Errors.Count} "
            + $"builtin={builtinDirectory} user={options.UserPluginDirectory} "
            + $"trust={options.TrustPath} allowUnsigned={trust.AllowUnsigned} "
            + $"requireManifest={trust.RequireManifest} requireSignature={trust.RequireSignature}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        await using var server = new TipServer(options.Endpoint, options.Token, catalog);
        try
        {
            await server.RunAsync(cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[indicator-host] fatal: {exception}");
            return 1;
        }
    }

    private static HostOptions ParseOptions(string[] args)
    {
        var endpoint = TipEndpoint.CreateDefault("tqsdk-indicator-host");
        var token = Guid.NewGuid().ToString("N");
        var userDirectory = Environment.GetEnvironmentVariable("TQSDK_INDICATOR_PLUGINS")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "tqsdk",
                "plugins",
                "indicators");
        var trustPath = PluginTrustSettings.DefaultPath;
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
                    address = RequireValue(args, ref index);
                    break;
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
                case "--trust":
                    trustPath = RequireValue(args, ref index);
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
        return new HostOptions(endpoint, token, userDirectory, trustPath);
    }

    private static string RequireValue(string[] args, ref int index)
    {
        if (++index >= args.Length) throw new ArgumentException($"missing value for {args[index - 1]}");
        return args[index];
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine(
            "TqSdk.IndicatorHost --transport unix|pipe --endpoint <path|name> "
            + "--token <token> [--plugins <dir>] [--trust <file>]");
    }
}
