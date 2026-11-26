using System.Net;
using System.Text;
using System.Text.Json;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;
using TqSdk.Trading.Client;

namespace TqSdk.Trading.Client.Tests;

public sealed class TqSdkTradingClientTests
{
    [Fact]
    public async Task ReadsTradingSnapshotWithAccountQuery()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return JsonResponse(
                """
                {
                  "account": {"balance": 1000000, "available": 800000},
                  "positions": {"SHFE.rb2701": {"instrument_id": "SHFE.rb2701", "volume_long": 2, "last_price": 3800}},
                  "orders": {"O1": {"order_id": "O1", "instrument_id": "SHFE.rb2701", "direction": "BUY", "offset": "OPEN", "volume_orign": 1, "volume_left": 1, "is_dead": false}},
                  "trades": {"T1": {"trade_id": "T1", "order_id": "O1", "instrument_id": "SHFE.rb2701", "price": 3800, "volume": 1}}
                }
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var snapshot = await client.GetTradingSnapshotAsync("default");

        Assert.NotNull(captured);
        Assert.Equal("/trading-snapshot?account=default", captured.RequestUri?.PathAndQuery);
        Assert.Equal(1_000_000, snapshot.Account?.Balance);
        Assert.Equal(2, snapshot.Positions?["SHFE.rb2701"].VolumeLong);
        Assert.Equal("BUY", snapshot.Orders?["O1"].Direction);
        Assert.Equal(3_800, snapshot.Trades?["T1"].Price);
    }

    [Fact]
    public async Task InsertOrderPostsSnakeCaseJson()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"success":true,"order_id":"O1","error":""}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.InsertOrderAsync(
            new InsertOrderRequestDto
            {
                InstrumentId = "SHFE.rb2701",
                ExchangeId = "SHFE",
                Direction = "BUY",
                Offset = "OPEN",
                PriceType = "LIMIT",
                LimitPrice = 3_800,
                Volume = 2,
            },
            "default");

        Assert.True(result.Success);
        Assert.Equal("O1", result.OrderId);
        Assert.NotNull(body);
        Assert.Contains("\"instrument_id\":\"SHFE.rb2701\"", body);
        Assert.Contains("\"direction\":\"BUY\"", body);
        Assert.Contains("\"volume\":2", body);
    }

    [Fact]
    public async Task CancelOrderUsesDeleteEndpoint()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return JsonResponse("""{"success":true,"order_id":"O1","error":""}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.CancelOrderAsync("O1", "default");

        Assert.True(result.Success);
        Assert.Equal(HttpMethod.Delete, captured?.Method);
        Assert.Equal("/order/O1?account=default", captured?.RequestUri?.PathAndQuery);
    }

    [Fact]
    public async Task CancelAllUsesPostEndpoint()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return JsonResponse("""{"success":true,"order_ids":["O1","O2"],"errors":[]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.CancelAllOrdersAsync("default");

        Assert.True(result.Success);
        Assert.Equal(2, result.OrderIds?.Count);
        Assert.Equal(HttpMethod.Post, captured?.Method);
        Assert.Equal("/orders/cancel-all?account=default", captured?.RequestUri?.PathAndQuery);
    }

    [Fact]
    public async Task FlattenPositionsPostsOptionalSymbol()
    {
        string? body = null;
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"success":true,"order_ids":["O3"],"errors":[]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.FlattenPositionsAsync("SHFE.rb2701", "default");

        Assert.True(result.Success);
        Assert.Equal(HttpMethod.Post, captured?.Method);
        Assert.Equal("/positions/flatten?account=default", captured?.RequestUri?.PathAndQuery);
        Assert.Contains("\"symbol\":\"SHFE.rb2701\"", body);
    }

    [Fact]
    public async Task ReversePositionPostsSymbol()
    {
        string? body = null;
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"success":true,"order_ids":["O4"],"errors":[]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.ReversePositionAsync("SHFE.rb2701", "default");

        Assert.True(result.Success);
        Assert.Equal("/positions/reverse?account=default", captured?.RequestUri?.PathAndQuery);
        Assert.Contains("\"symbol\":\"SHFE.rb2701\"", body);
    }

    [Fact]
    public async Task RollPositionPostsFromToAndVolume()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"success":true,"order_ids":["O5"],"errors":[]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        await client.RollPositionAsync("SHFE.rb2701", "SHFE.rb2705", 2, "default");

        Assert.Contains("\"from_symbol\":\"SHFE.rb2701\"", body);
        Assert.Contains("\"to_symbol\":\"SHFE.rb2705\"", body);
        Assert.Contains("\"volume\":2", body);
    }

    [Fact]
    public void TradingBookReplacesSnapshotsAndMergesDiffs()
    {
        var book = new TradingBook();
        book.Apply(
            new TradingDataDto
            {
                Account = new AccountSnapshotDto { Balance = 1_000, Available = 800 },
                Positions = new Dictionary<string, PositionSnapshotDto>
                {
                    ["A"] = new() { InstrumentId = "A", VolumeLong = 1 },
                },
                Orders = new Dictionary<string, OrderSnapshotDto>
                {
                    ["O1"] = new() { OrderId = "O1", InstrumentId = "A" },
                },
            },
            snapshot: true);
        book.Apply(
            new TradingDataDto
            {
                Account = new AccountSnapshotDto { Balance = 1_100, Available = 900 },
                Positions = new Dictionary<string, PositionSnapshotDto>
                {
                    ["A"] = new() { InstrumentId = "A", VolumeLong = 3 },
                },
                Orders = new Dictionary<string, OrderSnapshotDto>
                {
                    ["O2"] = new() { OrderId = "O2", InstrumentId = "B" },
                },
            },
            snapshot: false);

        var merged = book.Snapshot();
        Assert.Equal(1_100, merged.Account?.Balance);
        Assert.Equal(3, merged.Positions?["A"].VolumeLong);
        Assert.Equal(2, merged.Orders?.Count);

        book.Apply(
            new TradingDataDto
            {
                Orders = new Dictionary<string, OrderSnapshotDto>
                {
                    ["O3"] = new() { OrderId = "O3", InstrumentId = "C" },
                },
            },
            snapshot: true);
        var replaced = book.Snapshot();
        Assert.Single(replaced.Orders!);
        Assert.Empty(replaced.Positions!);
    }

    [Fact]
    public void StreamProtocolParsesTradingData()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "account": {"balance": 1000},
              "positions": {"SHFE.rb2701": {"instrument_id": "SHFE.rb2701", "volume_long": 4}},
              "orders": {},
              "trades": {}
            }
            """);

        var data = MarketStreamProtocol.ParseTradingData(document.RootElement);

        Assert.NotNull(data);
        Assert.Equal(1_000, data.Account?.Balance);
        Assert.Equal(4, data.Positions?["SHFE.rb2701"].VolumeLong);
    }

    [Fact]
    public async Task AlgoEndpointsUseAccountAndSnakeCaseJson()
    {
        string? body = null;
        var requests = new List<HttpRequestMessage>();
        var handler = new StubHandler(request =>
        {
            requests.Add(request);
            var path = request.RequestUri?.PathAndQuery ?? "";
            if (request.Method == HttpMethod.Post && path == "/algo?account=beta")
            {
                body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(
                    """
                    {
                      "success": true,
                      "task_id": "algo-1",
                      "account": "beta",
                      "algo": "ICEBERG",
                      "snapshot": {
                        "algo": "ICEBERG",
                        "status": "RUNNING",
                        "symbol": "SHFE.rb2701",
                        "direction": "BUY",
                        "offset": "OPEN",
                        "target_volume": 10,
                        "filled_volume": 2,
                        "children_sent": 2,
                        "active_volume": 1,
                        "active_children": 1,
                        "elapsed_ms": 1500,
                        "message": ""
                      }
                    }
                    """);
            }
            if (request.Method == HttpMethod.Get && path == "/algos?account=beta")
            {
                return JsonResponse(
                    """
                    {"account":"beta","algos":[{"task_id":"algo-1","algo":"ICEBERG","status":"RUNNING","symbol":"SHFE.rb2701","direction":"BUY","offset":"OPEN","target_volume":10,"filled_volume":2}]}
                    """);
            }
            return JsonResponse("""{"success":true,"task_id":"algo-1","account":"beta"}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var created = await client.SubmitAlgoAsync(
            new AlgoOrderRequestDto
            {
                Order = new InsertOrderRequestDto
                {
                    InstrumentId = "SHFE.rb2701",
                    Direction = "BUY",
                    Offset = "OPEN",
                    Volume = 10,
                },
                Algo = "ICEBERG",
                PriceMode = "PASSIVE",
                DisplayVolume = 2,
                Levels = 2,
            },
            "beta");
        var listed = await client.GetAlgosAsync("beta");
        var cancelled = await client.CancelAlgoAsync("algo-1", "beta");

        Assert.Equal("algo-1", created.TaskId);
        Assert.Equal(10, created.Snapshot?.TargetVolume);
        Assert.Equal("RUNNING", listed.Algos[0].Status);
        Assert.True(cancelled.Success);
        Assert.NotNull(body);
        Assert.Contains("\"algo\":\"ICEBERG\"", body);
        Assert.Contains("\"price_mode\":\"PASSIVE\"", body);
        Assert.Contains("\"display_volume\":2", body);
        Assert.Contains(requests, request =>
            request.Method == HttpMethod.Delete
            && request.RequestUri?.PathAndQuery == "/algo/algo-1?account=beta");
    }

    private static TqSdkConnectionOptions Options() => new()
    {
        BaseUri = new Uri("http://127.0.0.1:18091"),
    };

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
