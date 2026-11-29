using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Xunit;

namespace TqSdk.MarketData.Client.Tests;

/// <summary>
/// 真实本机 WebSocket 回放：欢迎帧、抖动推送、服务端主动断线、指数退避重连，
/// 验证客户端重连后继续合并行情且只保留最后值。
/// </summary>
public sealed class ReconnectIntegrationTests
{
    [Fact(Timeout = 20_000)]
    public async Task ReconnectsAfterDropAndResumesJitteredReplay()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var server = Task.Run(() => ServeAsync(listener));
        var statuses = new ConcurrentQueue<MarketStreamStatus>();
        var options = new TqSdkConnectionOptions
        {
            BaseUri = new Uri($"http://127.0.0.1:{port}"),
            Account = "default",
        };
        await using var client = new MarketStreamClient(options);
        client.StatusChanged += status => statuses.Enqueue(status);
        client.SetSubscription(["SHFE.rb2701"]);
        client.Start();

        Assert.True(
            await WaitUntilAsync(
                () => client.Quotes.TryGet("SHFE.rb2701", out var quote)
                      && quote is { LastPrice: >= 2_000 },
                TimeSpan.FromSeconds(10)),
            $"reconnect replay did not reach second session; statuses={string.Join(',', statuses)}");
        Assert.True(statuses.Count(status => status == MarketStreamStatus.Online) >= 2);
        Assert.Contains(MarketStreamStatus.Offline, statuses);

        await client.DisposeAsync();
        listener.Stop();
        try
        {
            await server.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            // The test client already proved reconnect; server shutdown is best-effort.
        }
        catch (WebSocketException)
        {
            // The client closed while the server was still replaying the second session.
        }
        catch (IOException)
        {
            // Same as above: best-effort server shutdown.
        }
    }

    private static async Task ServeAsync(HttpListener listener)
    {
        var random = new Random(17);
        try
        {
            for (var session = 1; session <= 2; session++)
            {
                var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var accepted = await context.AcceptWebSocketAsync(null);
                using var socket = accepted.WebSocket;
                await SendAsync(socket, "{\"type\":\"welcome\"}");
                for (var index = 1; index <= 20; index++)
                {
                    await Task.Delay(random.Next(0, 4));
                    var price = session * 1_000 + index;
                    try
                    {
                        await SendAsync(
                            socket,
                            $"{{\"type\":\"diff\",\"data\":{{\"quotes\":{{\"SHFE.rb2701\":{{\"last_price\":{price},\"volume\":{index}}}}}}}}}");
                    }
                    catch (WebSocketException)
                    {
                        break;
                    }
                    catch (IOException)
                    {
                        break;
                    }
                }
                if (session == 1)
                {
                    try
                    {
                        await socket.CloseOutputAsync(
                            WebSocketCloseStatus.EndpointUnavailable,
                            "simulated network drop",
                            CancellationToken.None);
                    }
                    catch (WebSocketException)
                    {
                        // Client may already have observed the drop.
                    }
                    socket.Abort();
                }
                else
                {
                    try
                    {
                        await Task.Delay(250);
                    }
                    catch (OperationCanceledException)
                    {
                        // Test teardown.
                    }
                }
            }
        }
        catch (Exception) when (!listener.IsListening)
        {
            // Listener stopped by test teardown.
        }
        catch (HttpListenerException)
        {
            // Listener stopped by test teardown.
        }
        catch (ObjectDisposedException)
        {
            // Listener stopped by test teardown.
        }
    }

    private static Task SendAsync(WebSocket socket, string text) =>
        socket.SendAsync(
            Encoding.UTF8.GetBytes(text),
            WebSocketMessageType.Text,
            true,
            CancellationToken.None);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
