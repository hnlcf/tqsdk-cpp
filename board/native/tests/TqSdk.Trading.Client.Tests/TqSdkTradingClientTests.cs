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
    public async Task ReadsPortfolioWithAllAccountsAndTotals()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return JsonResponse(
                """
                {
                  "accounts": {
                    "beta": {
                      "account": {"balance": 2000000, "available": 1500000, "margin": 100000, "float_profit": 500},
                      "label": "账户 B",
                      "primary": false,
                      "ready": true,
                      "positions": [{"instrument_id": "SHFE.rb2701", "volume_long": 2, "volume_short": 1, "float_profit": 500, "margin": 100000, "last_price": 3800}]
                    }
                  },
                  "positions": [{"account_id": "beta", "instrument_id": "SHFE.rb2701", "volume_long": 2}],
                  "totals": {"balance": 2000000, "available": 1500000, "margin": 100000, "float_profit": 500, "commission": 10}
                }
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var portfolio = await client.GetPortfolioAsync();

        Assert.Equal("/portfolio", captured?.RequestUri?.PathAndQuery);
        Assert.Equal(2_000_000, portfolio.Totals.Balance);
        Assert.Equal(500, portfolio.Totals.FloatProfit);
        var account = portfolio.Accounts["beta"];
        Assert.Equal("账户 B", account.Label);
        Assert.True(account.Ready);
        Assert.Single(account.Positions);
        Assert.Equal(2, account.Positions[0].VolumeLong);
    }

    [Fact]
    public async Task CreateAccountPostsLoopbackIpcSnakeCase()
    {
        string? body = null;
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse(
                """{"account_id":"ctp-a","label":"账户 A","primary":false,"ready":false}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.CreateAccountAsync(new AccountRegistrationRequestDto
        {
            Id = "ctp-a",
            Label = "账户 A",
            Ipc = new IpcEndpointDto
            {
                Transport = "tcp",
                TcpHost = "127.0.0.1",
                TcpPort = 14602,
                Encoding = "msgpack",
            },
        });

        Assert.Equal(HttpMethod.Post, captured?.Method);
        Assert.Equal("/accounts", captured?.RequestUri?.PathAndQuery);
        Assert.Equal("ctp-a", result.AccountId);
        Assert.Contains("\"id\":\"ctp-a\"", body);
        Assert.Contains("\"tcp_host\":\"127.0.0.1\"", body);
        Assert.Contains("\"tcp_port\":14602", body);
        Assert.DoesNotContain("password", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteAccountUsesDynamicAccountEndpoint()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return JsonResponse("""{"removed":true,"account_id":"ctp-a"}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var result = await client.DeleteAccountAsync("ctp/a");

        Assert.True(result.Removed);
        Assert.Equal(HttpMethod.Delete, captured?.Method);
        Assert.Equal("/accounts/ctp%2Fa", captured?.RequestUri?.PathAndQuery);
    }


    [Fact]
    public async Task SettlementQueryAndConfirmUseExpectedRoutes()
    {
        var requests = new List<HttpRequestMessage>();
        var bodies = new List<string>();
        var handler = new StubHandler(request =>
        {
            requests.Add(request);
            bodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "");
            if (request.RequestUri?.AbsolutePath == "/settlement")
            {
                return JsonResponse(
                    """{"trading_day":"20261128","settlement_id":12,"broker_id":"9999","account_id":"123","currency":"CNY","content":"结算单正文"}""");
            }
            return JsonResponse(
                """{"broker_id":"9999","investor_id":"123","confirm_date":"20261128","confirm_time":"160000","settlement_id":12,"account_id":"123","currency":"CNY"}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var settlement = await client.GetSettlementAsync("ctp-a", "20261128");
        var confirm = await client.ConfirmSettlementAsync("ctp-a", "20261128");

        Assert.Equal("结算单正文", settlement.Content);
        Assert.Equal("20261128", confirm.ConfirmDate);
        Assert.Equal("/settlement?account=ctp-a&trading_day=20261128", requests[0].RequestUri?.PathAndQuery);
        Assert.Equal(HttpMethod.Post, requests[1].Method);
        Assert.Equal("/settlement/confirm?account=ctp-a", requests[1].RequestUri?.PathAndQuery);
        Assert.Contains("\"trading_day\":\"20261128\"", bodies[1]);
    }

    [Fact]
    public async Task BankBalanceAndTransferPostSecretsInBodyNotUrl()
    {
        var requests = new List<HttpRequestMessage>();
        var bodies = new List<string>();
        var handler = new StubHandler(request =>
        {
            requests.Add(request);
            bodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "");
            if (request.RequestUri?.AbsolutePath == "/transfer/balance")
            {
                return JsonResponse(
                    """{"bank_account":"6222","account_id":"123","currency":"CNY","bank_available":5000,"bank_fetch":4000}""");
            }
            return JsonResponse(
                """{"success":true,"direction":"bank_to_future","bank_id":"ICBC","bank_account":"6222","account_id":"123","amount":1000,"currency":"CNY","plate_serial":9,"idempotency_key":"key-1"}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkTradingClient(Options(), http);

        var balance = await client.QueryBankBalanceAsync(
            new BankBalanceRequestDto
            {
                BankId = "ICBC",
                BankBranchId = "0001",
                BankAccount = "6222",
                BankPassword = "very-secret-password",
            },
            "ctp-a");
        var transfer = await client.SubmitTransferAsync(
            new TransferRequestDto
            {
                Direction = "bank_to_future",
                BankId = "ICBC",
                BankBranchId = "0001",
                BankAccount = "6222",
                BankPassword = "very-secret-password",
                Amount = 1000,
                IdempotencyKey = "key-1",
            },
            "ctp-a");

        Assert.Equal(5000, balance.BankAvailable);
        Assert.True(transfer.Success);
        Assert.Equal("/transfer/balance?account=ctp-a", requests[0].RequestUri?.PathAndQuery);
        Assert.Equal("/transfer?account=ctp-a", requests[1].RequestUri?.PathAndQuery);
        Assert.DoesNotContain("very-secret-password", requests[0].RequestUri?.ToString() ?? "");
        Assert.DoesNotContain("very-secret-password", requests[1].RequestUri?.ToString() ?? "");
        Assert.Contains("\"bank_password\":\"very-secret-password\"", bodies[0]);
        Assert.Contains("\"idempotency_key\":\"key-1\"", bodies[1]);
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
