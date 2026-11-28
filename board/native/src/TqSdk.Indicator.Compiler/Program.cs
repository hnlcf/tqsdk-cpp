using System.Text.Json;
using TqSdk.Indicator.Compiler;

var sources = new List<string>();
var pluginId = (string?)null;
var outputDirectory = (string?)null;
var cacheDirectory = (string?)null;
var directOutput = (string?)null;
var signKey = (string?)null;
var signKeyId = (string?)null;
for (var index = 0; index < args.Length; index++)
{
    switch (args[index])
    {
        case "--source":
        case "-s":
            sources.Add(Next(args, ref index));
            break;
        case "--id":
            pluginId = Next(args, ref index);
            break;
        case "--output-dir":
            outputDirectory = Next(args, ref index);
            break;
        case "--cache-dir":
            cacheDirectory = Next(args, ref index);
            break;
        case "--output":
        case "-o":
            directOutput = Next(args, ref index);
            break;
        case "--sign-key":
            signKey = Next(args, ref index);
            break;
        case "--key-id":
            signKeyId = Next(args, ref index);
            break;
        case "--help":
        case "-h":
            PrintUsage();
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument: {args[index]}");
            PrintUsage();
            return 2;
    }
}
if (sources.Count == 0)
{
    PrintUsage();
    return 2;
}
var compiler = new IndicatorCompilerService();
IndicatorCompileResult result;
if (directOutput is not null)
{
    result = await compiler.CompileAsync(sources, directOutput);
}
else
{
    outputDirectory ??= Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "tqsdk",
        "plugins",
        "indicators");
    cacheDirectory ??= Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "tqsdk",
        "cache",
        "indicator-compile");
    result = await compiler.CompileCachedAsync(
        sources,
        pluginId,
        cacheDirectory,
        outputDirectory);
}
if (result.Success && !string.IsNullOrWhiteSpace(signKey))
{
    try
    {
        IndicatorCompilerService.SignManifest(
            result.DllPath!,
            signKey,
            string.IsNullOrWhiteSpace(signKeyId) ? "local" : signKeyId);
    }
    catch (Exception exception)
    {
        result = new IndicatorCompileResult(
            false, result.Cached, result.DllPath, result.Diagnostics,
            "signing failed: " + exception.Message);
    }
}
Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
}));
return result.Success ? 0 : 1;

static string Next(string[] args, ref int index)
{
    if (++index >= args.Length) throw new ArgumentException($"missing value for {args[index - 1]}");
    return args[index];
}

static void PrintUsage()
{
    Console.Error.WriteLine(
        "TqSdk.Indicator.Compiler --source <file.fs|file.fsx> [--source ...] [--id <id>] "
        + "[--output-dir <dir>] [--cache-dir <dir>]\n"
        + "  install name and manifest id come from the plugin Descriptor.Id;"
        + " --id is only a cleanup hint\n"
        + "  or: --source <file> [--source ...] --output <plugin.dll>\n"
        + "  optional: --sign-key <ec-private-key.pem> --key-id <id>");
}
