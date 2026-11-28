using TqSdk.Indicator.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.IndicatorHost.Client;

public sealed class IndicatorHostException : Exception
{
    public IndicatorHostException(string code, string message)
        : base($"{code}: {message}")
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>TIP1 客户端；一个连接内串行发送请求，避免旧结果覆盖新结果。</summary>
public sealed class IndicatorHostClient : IAsyncDisposable
{
    private readonly TipConnection _connection;
    private readonly string _token;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private uint _nextRequestId;
    private bool _disposed;

    private IndicatorHostClient(TipConnection connection, string token)
    {
        _connection = connection;
        _token = token;
    }

    public static async Task<IndicatorHostClient> ConnectAsync(
        TipEndpoint endpoint,
        string token,
        CancellationToken cancellationToken = default)
    {
        var connection = await TipTransport.ConnectAsync(endpoint, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var client = new IndicatorHostClient(connection, token);
            await client.HelloAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task HelloAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            new TipHeader
            {
                Op = TipOps.Hello,
                Token = _token,
                RequestId = NextRequestId(),
            },
            ReadOnlyMemory<byte>.Empty,
            cancellationToken).ConfigureAwait(false);
        if (response.Header.ProtocolVersion != TipCodec.Version
            || response.Header.ApiVersion != IndicatorApi.Version)
        {
            throw new IndicatorHostException(
                TipErrorCodes.Internal,
                $"host ABI mismatch protocol={response.Header.ProtocolVersion} api={response.Header.ApiVersion}");
        }
    }

    public async Task<IndicatorDescriptor[]> ListAsync(
        CancellationToken cancellationToken = default) =>
        (await ListDetailedAsync(cancellationToken).ConfigureAwait(false)).Plugins;

    /// <summary>同时返回 host 加载失败的原因，便于界面提示清单/信任问题。</summary>
    public async Task<(IndicatorDescriptor[] Plugins, string[] Errors)> ListDetailedAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new TipHeader
            {
                Op = TipOps.List,
                RequestId = NextRequestId(),
            },
            ReadOnlyMemory<byte>.Empty,
            cancellationToken).ConfigureAwait(false);
        return (response.Header.Plugins ?? [], response.Header.LoadErrors ?? []);
    }

    public async Task<double[][]> ComputeAsync(
        IndicatorDescriptor descriptor,
        IReadOnlyList<IndicatorBar> bars,
        IReadOnlyDictionary<string, double> parameters,
        long barVersion,
        CancellationToken cancellationToken = default)
    {
        if (bars.Count is 0 or > IndicatorApi.MaxBars)
        {
            throw new ArgumentOutOfRangeException(nameof(bars));
        }
        if (bars.Count == 0 || descriptor.Outputs.Length == 0)
        {
            throw new ArgumentException("invalid descriptor");
        }
        var values = descriptor.Parameters
            .Select(parameter => parameters.TryGetValue(parameter.Id, out var value)
                ? value
                : parameter.Default)
            .ToArray();
        var payload = TipBinary.EncodeRequest(values, bars);
        var response = await SendAsync(
            new TipHeader
            {
                Op = TipOps.Compute,
                RequestId = NextRequestId(),
                PluginId = descriptor.Id,
                BarCount = bars.Count,
                ParamCount = values.Length,
                ParameterIds = descriptor.Parameters.Select(parameter => parameter.Id).ToArray(),
                BarVersion = barVersion,
            },
            payload,
            cancellationToken).ConfigureAwait(false);
        var outputs = TipBinary.DecodeOutputs(
            response.Payload,
            response.Header.OutputCount,
            bars.Count);
        return outputs;
    }

    private async Task<(TipHeader Header, byte[] Payload)> SendAsync(
        TipHeader request,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await TipCodec.WriteAsync(
                _connection.Stream,
                TipKind.Request,
                request,
                payload,
                cancellationToken).ConfigureAwait(false);
            var (kind, header, responsePayload) = await TipCodec
                .ReadAsync(_connection.Stream, cancellationToken)
                .ConfigureAwait(false);
            if (kind != TipKind.Response)
            {
                throw new IndicatorHostException(
                    TipErrorCodes.Internal,
                    "host returned a non-response frame");
            }
            if (header.RequestId != request.RequestId)
            {
                throw new IndicatorHostException(
                    TipErrorCodes.Internal,
                    "host response request id mismatch");
            }
            if (!string.IsNullOrWhiteSpace(header.ErrorCode))
            {
                throw new IndicatorHostException(
                    header.ErrorCode,
                    header.ErrorMessage ?? "host error");
            }
            return (header, responsePayload);
        }
        finally
        {
            _gate.Release();
        }
    }

    private uint NextRequestId() => unchecked(++_nextRequestId);

    public async Task UninstallAsync(
        string pluginId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new ArgumentException("plugin id required", nameof(pluginId));
        }
        await SendAsync(
            new TipHeader
            {
                Op = TipOps.Uninstall,
                RequestId = NextRequestId(),
                PluginId = pluginId,
            },
            ReadOnlyMemory<byte>.Empty,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        try
        {
            await SendAsync(
                new TipHeader
                {
                    Op = TipOps.Shutdown,
                    RequestId = NextRequestId(),
                },
                ReadOnlyMemory<byte>.Empty,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Host may close the socket immediately after responding.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _connection.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
