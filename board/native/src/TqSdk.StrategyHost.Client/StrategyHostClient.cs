using System.Text.Json;
using TqSdk.Indicator.Contracts;
using TqSdk.Strategy.Contracts;
using TqSdk.Host.Contracts;

namespace TqSdk.StrategyHost.Client;

public sealed class StrategyHostException(string code, string message)
    : Exception($"{code}: {message}")
{
    public string Code { get; } = code;
}

/// <summary>StrategyHost 的 TIP1 客户端；请求串行化，返回只含意图。</summary>
public sealed class StrategyHostClient : IAsyncDisposable
{
    private readonly TipConnection _connection;
    private readonly string _token;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private uint _nextRequestId;
    private bool _disposed;

    private StrategyHostClient(TipConnection connection, string token)
    {
        _connection = connection;
        _token = token;
    }

    public static async Task<StrategyHostClient> ConnectAsync(
        TipEndpoint endpoint,
        string token,
        CancellationToken cancellationToken = default)
    {
        var connection = await TipTransport.ConnectAsync(endpoint, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var client = new StrategyHostClient(connection, token);
            var response = await client.SendAsync(
                new TipHeader
                {
                    Op = StrategyOps.Hello,
                    Token = token,
                    RequestId = client.NextRequestId(),
                },
                ReadOnlyMemory<byte>.Empty,
                cancellationToken).ConfigureAwait(false);
            if (response.Header.ProtocolVersion != TipCodec.Version
                || response.Header.ApiVersion != StrategyApi.Version)
            {
                throw new StrategyHostException(
                    "ABI_MISMATCH",
                    $"host protocol={response.Header.ProtocolVersion} api={response.Header.ApiVersion}");
            }
            return client;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<StrategyDescriptor[]> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new TipHeader
            {
                Op = StrategyOps.List,
                RequestId = NextRequestId(),
            },
            ReadOnlyMemory<byte>.Empty,
            cancellationToken).ConfigureAwait(false);
        return response.Payload.Length == 0
            ? []
            : JsonSerializer.Deserialize(
                  response.Payload,
                  StrategyJsonContext.Default.StrategyDescriptorArray)
              ?? [];
    }

    public Task StartAsync(
        StrategyDescriptor descriptor,
        IReadOnlyDictionary<string, double>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var values = (parameters ?? new Dictionary<string, double>())
            .ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.Ordinal);
        return SendAsync(
            new TipHeader
            {
                Op = StrategyOps.Start,
                RequestId = NextRequestId(),
                PluginId = descriptor.Id,
            },
            JsonSerializer.SerializeToUtf8Bytes(
                values,
                StrategyJsonContext.Default.DictionaryStringDouble),
            cancellationToken);
    }

    public async Task<StrategyDecision> SendEventAsync(
        string strategyId,
        StrategyEvent value,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new TipHeader
            {
                Op = StrategyOps.Event,
                RequestId = NextRequestId(),
                PluginId = strategyId,
            },
            JsonSerializer.SerializeToUtf8Bytes(
                value,
                StrategyJsonContext.Default.StrategyEvent),
            cancellationToken).ConfigureAwait(false);
        return response.Payload.Length == 0
            ? new StrategyDecision([])
            : JsonSerializer.Deserialize(
                  response.Payload,
                  StrategyJsonContext.Default.StrategyDecision)
              ?? new StrategyDecision([]);
    }

    public Task StopAsync(string strategyId, CancellationToken cancellationToken = default) =>
        SendAsync(
            new TipHeader
            {
                Op = StrategyOps.Stop,
                RequestId = NextRequestId(),
                PluginId = strategyId,
            },
            ReadOnlyMemory<byte>.Empty,
            cancellationToken);

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(
                new TipHeader
                {
                    Op = StrategyOps.Shutdown,
                    RequestId = NextRequestId(),
                },
                ReadOnlyMemory<byte>.Empty,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Host may close immediately after acknowledging shutdown.
        }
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
            if (kind != TipKind.Response || header.RequestId != request.RequestId)
            {
                throw new StrategyHostException("PROTOCOL", "invalid host response");
            }
            if (!string.IsNullOrWhiteSpace(header.ErrorCode))
            {
                throw new StrategyHostException(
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _connection.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
