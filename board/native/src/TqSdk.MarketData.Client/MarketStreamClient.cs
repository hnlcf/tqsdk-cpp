using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TqSdk.Contracts;

namespace TqSdk.MarketData.Client;

public enum MarketStreamStatus
{
    Offline,
    Connecting,
    Online,
}

/// <summary>
/// node /stream WebSocket 客户端：后台线程只把收到的 quote/trade diff 合并进
/// <see cref="QuoteBook"/> 和 TradingBook，不触碰 Avalonia 控件。
/// UI 通过 250ms 定时器采样，避免每个 tick 触发布局。
/// 关键状态：Offline/Connecting/Online；断线按指数退避重连。
/// </summary>
public sealed class MarketStreamClient : IAsyncDisposable
{
    private readonly TqSdkConnectionOptions _options;
    private readonly QuoteBook _quotes;
    private readonly object _subscriptionGate = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly HashSet<string> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KlineSubscriptionDto> _klines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _topics = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private ClientWebSocket? _socket;
    private volatile bool _online;
    private int _retry;
    private bool _disposed;

    public MarketStreamClient(TqSdkConnectionOptions options, QuoteBook? quotes = null)
    {
        _options = options;
        _quotes = quotes ?? new QuoteBook();
    }

    public QuoteBook Quotes => _quotes;

    public event Action<MarketStreamStatus>? StatusChanged;
    public event Action? QuotesChanged;
    public event Action<TradingDataDto, bool>? TradeDataReceived;
    public event Action<Exception>? Error;

    public void SetSubscription(
        IReadOnlyCollection<string> symbols,
        IReadOnlyCollection<KlineSubscriptionDto>? klines = null,
        IReadOnlyCollection<string>? topics = null)
    {
        List<string> releasedSymbols;
        List<KlineSubscriptionDto> releasedKlines;
        bool changed;
        bool shouldSend;
        lock (_subscriptionGate)
        {
            var nextSymbols = new HashSet<string>(symbols.Where(s => !string.IsNullOrWhiteSpace(s)));
            var nextKlines = (klines ?? []).ToDictionary(
                k => $"{k.Symbol}|{k.DurationNs}",
                StringComparer.Ordinal);
            var nextTopics = new HashSet<string>(topics ?? [], StringComparer.Ordinal);

            releasedSymbols = _symbols.Where(s => !nextSymbols.Contains(s)).ToList();
            releasedKlines = _klines
                .Where(pair => !nextKlines.ContainsKey(pair.Key))
                .Select(pair => pair.Value)
                .ToList();

            changed = !nextSymbols.SetEquals(_symbols)
                || nextKlines.Count != _klines.Count
                || nextKlines.Keys.Any(key => !_klines.ContainsKey(key))
                || !nextTopics.SetEquals(_topics);

            _symbols.Clear();
            _symbols.UnionWith(nextSymbols);
            _klines.Clear();
            foreach (var (key, value) in nextKlines) _klines[key] = value;
            _topics.Clear();
            _topics.UnionWith(nextTopics);

            shouldSend = changed && _online;
        }

        if (shouldSend)
        {
            _ = SendSubscriptionChangeAsync(releasedSymbols, releasedKlines, CancellationToken.None);
        }
    }

    public void Start(CancellationToken cancellationToken = default)
    {
        if (_runTask is not null) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runTask = RunAsync(_cts.Token);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                StatusChanged?.Invoke(MarketStreamStatus.Connecting);
                using var socket = new ClientWebSocket();
                _socket = socket;
                await socket.ConnectAsync(_options.BuildWebSocketUri(), cancellationToken)
                    .ConfigureAwait(false);
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var pingTask = PingLoopAsync(socket, pingCts.Token);
                await ReceiveLoopAsync(socket, cancellationToken).ConfigureAwait(false);
                pingCts.Cancel();
                try
                {
                    await pingTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown/reconnect.
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Error?.Invoke(exception);
            }
            finally
            {
                _online = false;
                _socket = null;
                StatusChanged?.Invoke(MarketStreamStatus.Offline);
            }

            if (cancellationToken.IsCancellationRequested) break;
            var delay = Math.Min(10_000, 300 * (1 << Math.Min(5, _retry++)));
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length));
            message.SetLength(0);
            HandleMessage(text);
        }
    }

    private async Task PingLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            await SendTextAsync(socket, "{\"op\":\"ping\"}", cancellationToken).ConfigureAwait(false);
        }
    }

    private void HandleMessage(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var typeElement)) return;
            var type = typeElement.GetString();
            if (type == "welcome")
            {
                _retry = 0;
                _online = true;
                StatusChanged?.Invoke(MarketStreamStatus.Online);
                _ = SendFullSubscriptionAsync(CancellationToken.None);
                return;
            }
            if (type is not ("snapshot" or "diff")) return;
            if (!root.TryGetProperty("data", out var data)) return;
            var quotes = MarketStreamProtocol.ParseQuotes(data);
            if (quotes.Count > 0)
            {
                _quotes.Apply(quotes);
                QuotesChanged?.Invoke();
            }
            var trading = MarketStreamProtocol.ParseTradingData(data);
            if (trading is not null)
            {
                TradeDataReceived?.Invoke(trading, type == "snapshot");
            }
        }
        catch (JsonException exception)
        {
            Error?.Invoke(exception);
        }
    }

    private async Task SendSubscriptionChangeAsync(
        IReadOnlyCollection<string> releasedSymbols,
        IReadOnlyCollection<KlineSubscriptionDto> releasedKlines,
        CancellationToken cancellationToken)
    {
        if (releasedSymbols.Count > 0 || releasedKlines.Count > 0)
        {
            var release = new SubscribeRequestDto
            {
                Release = true,
                Symbols = releasedSymbols.ToArray(),
                Klines = releasedKlines.ToArray(),
            };
            var json = JsonSerializer.Serialize(release, ContractsJsonContext.Default.SubscribeRequestDto);
            await SendTextAsync(json, cancellationToken).ConfigureAwait(false);
        }
        await SendFullSubscriptionAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SendFullSubscriptionAsync(CancellationToken cancellationToken)
    {
        SubscribeRequestDto request;
        lock (_subscriptionGate)
        {
            request = new SubscribeRequestDto
            {
                Symbols = _symbols.ToArray(),
                Klines = _klines.Values.ToArray(),
                Topics = _topics.ToArray(),
            };
        }
        var json = JsonSerializer.Serialize(request, ContractsJsonContext.Default.SubscribeRequestDto);
        await SendTextAsync(json, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendTextAsync(string json, CancellationToken cancellationToken)
    {
        var socket = _socket;
        if (socket is null) return;
        await SendTextAsync(socket, json, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open) return;
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (socket.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        var socket = _socket;
        if (socket is { State: WebSocketState.Open })
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "client dispose", CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort close.
            }
        }
        if (_runTask is not null)
        {
            try
            {
                await _runTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }
        _cts?.Dispose();
        _sendGate.Dispose();
    }
}
