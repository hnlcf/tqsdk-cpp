using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.MarketData.Client.Tests;

public sealed class QuoteBookTests
{
    [Fact]
    public void SparseDiffsPreservePreviousEffectiveFields()
    {
        var book = new QuoteBook();
        book.Apply("SHFE.rb2701", new QuoteDto
        {
            LastPrice = 3_800,
            Open = 3_790,
            PreSettlement = 3_700,
            Volume = 10,
        });
        book.Apply("SHFE.rb2701", new QuoteDto
        {
            LastPrice = null,
            Open = 3_791,
            Volume = 12,
        });

        Assert.True(book.TryGet("SHFE.rb2701", out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Equal(3_800, snapshot.LastPrice);
        Assert.Equal(3_791, snapshot.Open);
        Assert.Equal(3_700, snapshot.PreSettlement);
        Assert.Equal(12, snapshot.Volume);
    }
}

public sealed class MarketStreamProtocolTests
{
    [Fact]
    public void ParsesQuoteMapFromSnapshotPayload()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "quotes": {
                "SHFE.rb2701": {"last_price": 3800, "volume": 12},
                "DCE.m2701": {"last_price": 3100, "open_interest": 1000}
              },
              "account": {"balance": 1000000}
            }
            """);

        var quotes = MarketStreamProtocol.ParseQuotes(document.RootElement);

        Assert.Equal(2, quotes.Count);
        Assert.Equal(3_800, quotes["SHFE.rb2701"].LastPrice);
        Assert.Equal(1_000, quotes["DCE.m2701"].OpenInterest);
    }

    [Fact]
    public void ParsesFiveLevelBookAndHighestLowest()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "quotes": {
                "SHFE.rb2701": {
                  "last_price": 3062,
                  "highest": 3075,
                  "lowest": 3014,
                  "bid_price1": 3061, "bid_price2": 3060, "bid_price3": 3059,
                  "bid_price4": 3058, "bid_price5": 3057,
                  "ask_price1": 3062, "ask_price2": 3063, "ask_price3": 3064,
                  "ask_price4": 3065, "ask_price5": 3066,
                  "bid_volume1": 240, "bid_volume2": 451, "bid_volume3": 352,
                  "bid_volume4": 944, "bid_volume5": 479,
                  "ask_volume1": 1, "ask_volume2": 193, "ask_volume3": 563,
                  "ask_volume4": 1294, "ask_volume5": 369
                }
              }
            }
            """);

        var quotes = MarketStreamProtocol.ParseQuotes(document.RootElement);
        var book = new QuoteBook();
        book.Apply(quotes);
        Assert.True(book.TryGet("SHFE.rb2701", out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Equal(3_075, snapshot.High);
        Assert.Equal(3_014, snapshot.Low);
        Assert.Equal(3_066, snapshot.AskPrice5);
        Assert.Equal(1_294, snapshot.AskVolume4);
        Assert.Equal(3_057, snapshot.BidPrice5);
        Assert.Equal(944, snapshot.BidVolume4);
    }

    [Fact]
    public void MissingQuotesProducesEmptyMap()
    {
        using var document = JsonDocument.Parse("""{"account":{"balance":1}}""");
        Assert.Empty(MarketStreamProtocol.ParseQuotes(document.RootElement));
    }
}

public sealed class ConnectionOptionsTests
{
    [Fact]
    public void BuildsWebSocketUriWithAccountAndToken()
    {
        var options = new TqSdkConnectionOptions
        {
            BaseUri = new Uri("http://192.168.3.10:18081"),
            Account = "default",
            Token = "token value",
        };

        Assert.Equal(
            "ws://192.168.3.10:18081/stream?account=default&encoding=json&token=token%20value",
            options.BuildWebSocketUri().AbsoluteUri);
    }
}

public sealed class RestClientTests
{
    [Fact]
    public async Task ParsesKlineResponseAndSendsAuthHeader()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "symbol": "SHFE.rb2701",
                      "duration_ns": 60000000000,
                      "bars": [{"datetime": 1760000000000000000, "open": 1, "high": 2, "low": 0.5, "close": 1.5, "volume": 10}],
                      "has_more": true,
                      "next_before": 1760000000000000000
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkRestClient(
            new TqSdkConnectionOptions { BaseUri = new Uri("http://localhost:18081"), Token = "secret" },
            http);

        var response = await client.GetKlineAsync("SHFE.rb2701", 60_000_000_000, 500, width: 600);

        Assert.NotNull(captured);
        Assert.Equal("Bearer", captured.Headers.Authorization?.Scheme);
        Assert.Equal("secret", captured.Headers.Authorization?.Parameter);
        Assert.Equal("/kline/SHFE.rb2701/60000000000?limit=500&width=600", captured.RequestUri?.PathAndQuery);
        Assert.Single(response.Bars);
        Assert.Equal(1.5, response.Bars[0].Close);
        Assert.True(response.HasMore);
    }

    [Fact]
    public async Task SurfacesServerError()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"bad symbol"}""", Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkRestClient(
            new TqSdkConnectionOptions { BaseUri = new Uri("http://localhost:18081") },
            http);

        var error = await Assert.ThrowsAsync<TqSdkHttpException>(() =>
            client.GetKlineAsync("bad", 60_000_000_000));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal("bad symbol", error.Message);
    }

    [Fact]
    public async Task LoadsOptionProductsAndChain()
    {
        HttpRequestMessage? productsRequest = null;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/catalog/options/products", StringComparison.Ordinal) == true)
            {
                productsRequest = request;
                return JsonResponse(
                    """
                    {"products":[{"exchange":"CFFEX","product":"IO","product_name":"沪深300指数期权","underlying_symbol":"CSI.000300","expire_datetime":1797577200,"calls":127,"puts":127}]}
                    """);
            }
            return JsonResponse(
                """
                {
                  "underlying":"CSI.000300",
                  "expire_datetime":1797577200,
                  "calls":[{"instrument_id":"CFFEX.IO2612-C-4000","strike_price":4000,"price_decs":1,"quote":{"last_price":88.2,"bid_price1":88.0,"ask_price1":88.4,"volume":12,"open_interest":100}}],
                  "puts":[{"instrument_id":"CFFEX.IO2612-P-4000","strike_price":4000,"price_decs":1,"quote":{"last_price":70.2}}]
                }
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkRestClient(
            new TqSdkConnectionOptions { BaseUri = new Uri("http://localhost:18081") },
            http);

        var products = await client.GetOptionProductsAsync();
        var chain = await client.GetOptionChainAsync("CSI.000300");

        Assert.NotNull(productsRequest);
        Assert.Equal("/catalog/options/products", productsRequest.RequestUri?.PathAndQuery);
        Assert.Single(products.Products);
        Assert.Equal("沪深300指数期权", products.Products[0].ProductName);
        Assert.Single(chain.Calls);
        Assert.Equal(4000, chain.Calls[0].StrikePrice);
        Assert.Equal(88.2, chain.Calls[0].Quote?.LastPrice);
        Assert.Single(chain.Puts);
    }

    [Fact]
    public async Task LoadsOptionSurfaceAndSendsModelQuery()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return JsonResponse(
                """
                {
                  "underlying":"CSI.000300",
                  "spot":4000,
                  "model":"american",
                  "steps":120,
                  "expiries":[
                    {
                      "expire_datetime":1797577200,
                      "time_to_expiry":0.08,
                      "atm_strike":4000,
                      "rows":[
                        {
                          "instrument_id":"CFFEX.IO2612-C-4000",
                          "right":"CALL",
                          "strike":4000,
                          "time_to_expiry":0.08,
                          "market_price":88.2,
                          "implied_volatility":0.2,
                          "price":89.1,
                          "intrinsic":0,
                          "time_value":89.1,
                          "greeks":{"delta":0.5,"gamma":0.001,"theta":-2,"vega":12,"rho":1}
                        }
                      ]
                    }
                  ]
                }
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkRestClient(
            new TqSdkConnectionOptions { BaseUri = new Uri("http://localhost:18081") },
            http);

        var surface = await client.GetOptionSurfaceAsync("CSI.000300", spot: 4000, steps: 120);

        Assert.NotNull(captured);
        Assert.Equal(
            "/option/surface/CSI.000300?model=american&steps=120&spot=4000",
            captured.RequestUri?.PathAndQuery);
        Assert.Single(surface.Expiries);
        Assert.Equal(4000, surface.Expiries[0].AtmStrike);
        Assert.Equal(0.2, surface.Expiries[0].Rows[0].ImpliedVolatility);
    }

    [Fact]
    public async Task ReadsRuntimeStatusEndpoints()
    {
        var paths = new List<string>();
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            paths.Add(path);
            return path switch
            {
                "/readyz" => JsonResponse(
                    """{"ready":true,"md":{"connected":true},"td":{"phase":"open","expected_disconnect":false}}"""),
                "/metrics" => JsonResponse("""{"gateway":{"process":{"pid":42,"uptime_ms":1000}}}"""),
                "/tick-cache/status" => JsonResponse(
                    """{"enabled":false,"ready":false,"accepted":0,"written":0,"pending":0,"dropped":0}"""),
                "/kline-cache/status" => JsonResponse(
                    """{"enabled":true,"ready":true,"accepted":10,"written":9,"pending":1}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        using var http = new HttpClient(handler);
        using var client = new TqSdkRestClient(
            new TqSdkConnectionOptions { BaseUri = new Uri("http://localhost:18081") },
            http);

        var ready = await client.GetReadyzAsync();
        var metrics = await client.GetMetricsAsync();
        var tick = await client.GetTickCacheStatusAsync();
        var kline = await client.GetKlineCacheStatusAsync();

        Assert.True(ready.GetProperty("ready").GetBoolean());
        Assert.Equal(42, metrics.GetProperty("gateway").GetProperty("process").GetProperty("pid").GetInt32());
        Assert.False(tick.GetProperty("enabled").GetBoolean());
        Assert.True(kline.GetProperty("ready").GetBoolean());
        Assert.Equal(
            ["/readyz", "/metrics", "/tick-cache/status", "/kline-cache/status"],
            paths);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}


public sealed class QuoteBookThroughputTests(ITestOutputHelper output)
{
    [Fact]
    public void AppliesOneHundredThousandSparseDiffs()
    {
        var book = new QuoteBook();
        var stopwatch = Stopwatch.StartNew();
        for (var index = 0; index < 100_000; index++)
        {
            book.Apply(
                "SHFE.rb2701",
                new QuoteDto
                {
                    LastPrice = 3_800 + index % 20,
                    Volume = index,
                    BidPrice1 = index % 3 == 0 ? null : 3_799,
                });
        }
        stopwatch.Stop();
        output.WriteLine($"100k sparse diffs: {stopwatch.Elapsed.TotalMilliseconds:F1} ms");

        Assert.True(book.TryGet("SHFE.rb2701", out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Equal(99_999, snapshot.Volume);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }
}
