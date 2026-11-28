using System.Security.Cryptography;
using System.Text;
using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost;

internal sealed class TipServer : IAsyncDisposable
{
    private readonly TipEndpoint _endpoint;
    private readonly string _token;
    private readonly PluginCatalog _catalog;
    private readonly CancellationTokenSource _shutdown = new();
    private ITipListener? _listener;
    private bool _shutdownRequested;

    public TipServer(TipEndpoint endpoint, string token, PluginCatalog catalog)
    {
        _endpoint = endpoint;
        _token = token;
        _catalog = catalog;
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdown.Token);
        var token = linked.Token;
        _listener = TipTransport.Listen(_endpoint);
        Console.Out.WriteLine($"READY {_endpoint.TransportName} {_endpoint.Address}");
        Console.Out.Flush();
        Log($"ready transport={_endpoint.TransportName} plugins={_catalog.Plugins.Count} errors={_catalog.Errors.Count}");

        while (!token.IsCancellationRequested && !_shutdownRequested)
        {
            TipConnection connection;
            try
            {
                connection = await _listener.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception exception)
            {
                Log($"accept failed: {exception.Message}");
                break;
            }
            await using (connection)
            {
                await HandleClientAsync(connection.Stream, token).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(Stream stream, CancellationToken cancellationToken)
    {
        var authenticated = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            TipKind kind;
            TipHeader request;
            byte[] payload;
            try
            {
                (kind, request, payload) = await TipCodec
                    .ReadAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                Log($"frame read failed: {exception.Message}");
                return;
            }
            if (kind != TipKind.Request)
            {
                await WriteErrorAsync(
                    stream,
                    request,
                    TipErrorCodes.BadRequest,
                    "expected request frame",
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                if (string.Equals(request.Op, TipOps.Hello, StringComparison.Ordinal))
                {
                    if (!TokenMatches(request.Token))
                    {
                        await WriteErrorAsync(
                            stream,
                            request,
                            TipErrorCodes.Unauthorized,
                            "invalid host token",
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    authenticated = true;
                    var response = BaseResponse(request);
                    response.ProtocolVersion = TipCodec.Version;
                    response.ApiVersion = IndicatorApi.Version;
                    response.HostVersion = typeof(TipServer).Assembly.GetName().Version?.ToString();
                    await TipCodec.WriteAsync(
                        stream,
                        TipKind.Response,
                        response,
                        ReadOnlyMemory<byte>.Empty,
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!authenticated)
                {
                    await WriteErrorAsync(
                        stream,
                        request,
                        TipErrorCodes.Unauthorized,
                        "hello required",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(request.Op, TipOps.List, StringComparison.Ordinal))
                {
                    var response = BaseResponse(request);
                    response.Plugins = _catalog.Descriptors;
                    response.LoadErrors = _catalog.Errors
                        .Select(error => $"{Path.GetFileName(error.Path)}: {error.Message}")
                        .ToArray();
                    await TipCodec.WriteAsync(
                        stream,
                        TipKind.Response,
                        response,
                        ReadOnlyMemory<byte>.Empty,
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(request.Op, TipOps.Compute, StringComparison.Ordinal))
                {
                    await ComputeAsync(stream, request, payload, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(request.Op, TipOps.Uninstall, StringComparison.Ordinal))
                {
                    await UninstallAsync(stream, request, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(request.Op, TipOps.Shutdown, StringComparison.Ordinal))
                {
                    var response = BaseResponse(request);
                    await TipCodec.WriteAsync(
                        stream,
                        TipKind.Response,
                        response,
                        ReadOnlyMemory<byte>.Empty,
                        cancellationToken).ConfigureAwait(false);
                    _shutdownRequested = true;
                    _shutdown.Cancel();
                    return;
                }

                await WriteErrorAsync(
                    stream,
                    request,
                    TipErrorCodes.BadRequest,
                    $"unknown op {request.Op}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log($"request {request.Op} failed: {exception}");
                await WriteErrorAsync(
                    stream,
                    request,
                    TipErrorCodes.Internal,
                    exception.Message,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task UninstallAsync(
        Stream stream,
        TipHeader request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId))
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.BadRequest,
                "plugin id required",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!_catalog.TryRemoveUserPlugin(request.PluginId, out var path, out var error))
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.NotFound,
                error ?? "plugin not found",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        Log($"uninstalled {request.PluginId} ({path})");
        var response = BaseResponse(request);
        await TipCodec.WriteAsync(
            stream,
            TipKind.Response,
            response,
            ReadOnlyMemory<byte>.Empty,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ComputeAsync(
        Stream stream,
        TipHeader request,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId)
            || _catalog.Find(request.PluginId) is not { } plugin)
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.NotFound,
                "plugin not found",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        var descriptor = plugin.Descriptor;
        if (request.BarCount is <= 0 or > IndicatorApi.MaxBars
            || request.ParamCount != descriptor.Parameters.Length)
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.Limit,
                "invalid bar/parameter count",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        var (parameterValues, bars) = TipBinary.DecodeRequest(
            payload,
            request.BarCount,
            request.ParamCount);
        var parameterIds = request.ParameterIds ?? descriptor.Parameters.Select(item => item.Id).ToArray();
        if (parameterIds.Length != descriptor.Parameters.Length)
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.BadRequest,
                "parameter id count mismatch",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        var parameters = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var index = 0; index < parameterIds.Length; index++)
        {
            var definition = descriptor.Parameters.FirstOrDefault(
                item => string.Equals(item.Id, parameterIds[index], StringComparison.Ordinal));
            if (definition is null)
            {
                await WriteErrorAsync(
                    stream,
                    request,
                    TipErrorCodes.BadRequest,
                    $"unknown parameter {parameterIds[index]}",
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            var value = parameterValues[index];
            if (!double.IsFinite(value)
                || value < definition.Min
                || value > definition.Max)
            {
                await WriteErrorAsync(
                    stream,
                    request,
                    TipErrorCodes.BadRequest,
                    $"parameter {definition.Id} out of range",
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            parameters[definition.Id] = value;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        double[][] outputs;
        try
        {
            outputs = await Task.Run(
                    () => plugin.Compute(bars, parameters, timeout.Token),
                    timeout.Token)
                .WaitAsync(TimeSpan.FromSeconds(2.5), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.Timeout,
                "indicator computation timed out",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (TimeoutException)
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.Timeout,
                "indicator computation timed out",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.Plugin,
                exception.Message,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (outputs.Length is 0 or > IndicatorApi.MaxOutputs
            || outputs.Any(channel => channel.Length != bars.Length))
        {
            await WriteErrorAsync(
                stream,
                request,
                TipErrorCodes.Limit,
                "indicator output shape is invalid",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        var response = BaseResponse(request);
        response.OutputCount = outputs.Length;
        response.BarCount = bars.Length;
        await TipCodec.WriteAsync(
            stream,
            TipKind.Response,
            response,
            TipBinary.EncodeOutputs(outputs),
            cancellationToken).ConfigureAwait(false);
    }

    private static TipHeader BaseResponse(TipHeader request) => new()
    {
        RequestId = request.RequestId,
        Op = request.Op,
    };

    private static Task WriteErrorAsync(
        Stream stream,
        TipHeader request,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        var response = BaseResponse(request);
        response.ErrorCode = code;
        response.ErrorMessage = message;
        return TipCodec.WriteAsync(
            stream,
            TipKind.Response,
            response,
            ReadOnlyMemory<byte>.Empty,
            cancellationToken);
    }

    private bool TokenMatches(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var actual = Encoding.UTF8.GetBytes(value);
        var expected = Encoding.UTF8.GetBytes(_token);
        return actual.Length == expected.Length
               && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static void Log(string message) =>
        Console.Error.WriteLine($"[indicator-host] {message}");

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        if (_listener is not null)
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
            _listener = null;
        }
        _shutdown.Dispose();
    }
}
