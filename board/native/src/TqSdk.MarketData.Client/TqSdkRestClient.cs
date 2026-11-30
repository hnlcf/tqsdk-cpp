using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TqSdk.Contracts;

namespace TqSdk.MarketData.Client;

public interface IMarketDataApi
{
    Task<KlineResponseDto> GetKlineAsync(
        string symbol,
        long durationNs,
        int limit = 500,
        long? before = null,
        int? width = null,
        CancellationToken cancellationToken = default);

    Task<CatalogResponseDto> GetInstrumentsAsync(
        int limit = 20_000,
        int offset = 0,
        string? query = null,
        string? exchange = null,
        string? classes = null,
        bool includeExpired = false,
        CancellationToken cancellationToken = default);
}

public sealed class TqSdkRestClient : IMarketDataApi, IDisposable
{
    private readonly HttpClient _http;
    private readonly TqSdkConnectionOptions _options;
    private readonly bool _ownsHttpClient;

    public TqSdkRestClient(
        TqSdkConnectionOptions options,
        HttpClient? httpClient = null,
        bool ownsHttpClient = false)
    {
        _options = options;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsHttpClient = ownsHttpClient || httpClient is null;
        if (!string.IsNullOrWhiteSpace(options.Token))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.Token);
        }
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<KlineResponseDto> GetKlineAsync(
        string symbol,
        long durationNs,
        int limit = 500,
        long? before = null,
        int? width = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string> { $"limit={limit}" };
        if (before is > 0)
        {
            query.Add($"before={before.Value}");
        }
        if (width is > 0)
        {
            query.Add($"width={width.Value}");
        }

        var relative = $"kline/{Uri.EscapeDataString(symbol)}/{durationNs}?{string.Join('&', query)}";
        return await GetJsonAsync(relative, ContractsJsonContext.Default.KlineResponseDto, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<CatalogResponseDto> GetInstrumentsAsync(
        int limit = 20_000,
        int offset = 0,
        string? query = null,
        string? exchange = null,
        string? classes = null,
        bool includeExpired = false,
        CancellationToken cancellationToken = default)
    {
        var parameters = new List<string>
        {
            $"limit={limit}",
            $"offset={offset}",
            $"include_expired={(includeExpired ? "true" : "false")}",
        };
        if (!string.IsNullOrWhiteSpace(query)) parameters.Add($"q={Uri.EscapeDataString(query)}");
        if (!string.IsNullOrWhiteSpace(exchange)) parameters.Add($"exchange={Uri.EscapeDataString(exchange)}");
        if (!string.IsNullOrWhiteSpace(classes)) parameters.Add($"classes={Uri.EscapeDataString(classes)}");
        var relative = $"catalog/instruments?{string.Join('&', parameters)}";
        return await GetJsonAsync(relative, ContractsJsonContext.Default.CatalogResponseDto, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<TradingStatusDto> GetTradingStatusAsync(
        string? account = null,
        CancellationToken cancellationToken = default)
    {
        var query = string.IsNullOrWhiteSpace(account)
            ? ""
            : $"?account={Uri.EscapeDataString(account)}";
        return GetJsonAsync(
            "trading-status" + query,
            ContractsJsonContext.Default.TradingStatusDto,
            cancellationToken);
    }

    public Task<HolidayStatusDto> GetHolidayStatusAsync(
        CancellationToken cancellationToken = default) =>
        GetJsonAsync(
            "holiday/status",
            ContractsJsonContext.Default.HolidayStatusDto,
            cancellationToken);

    public Task<OptionProductsResponseDto> GetOptionProductsAsync(
        CancellationToken cancellationToken = default) =>
        GetJsonAsync(
            "catalog/options/products",
            ContractsJsonContext.Default.OptionProductsResponseDto,
            cancellationToken);

    public Task<OptionChainResponseDto> GetOptionChainAsync(
        string underlying,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync(
            $"catalog/option-chain/{Uri.EscapeDataString(underlying)}",
            ContractsJsonContext.Default.OptionChainResponseDto,
            cancellationToken);

    public Task<OptionAnalyticsResponseDto> GetOptionAnalyticsAsync(
        string underlying,
        double? spot = null,
        CancellationToken cancellationToken = default)
    {
        var query = spot is > 0 ? $"&spot={spot.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "";
        return GetJsonAsync(
            $"option/analytics/{Uri.EscapeDataString(underlying)}?steps=40{query}",
            ContractsJsonContext.Default.OptionAnalyticsResponseDto,
            cancellationToken);
    }

    public Task<OptionSurfaceResponseDto> GetOptionSurfaceAsync(
        string underlying,
        double? spot = null,
        double? rate = null,
        double? dividend = null,
        double? volatility = null,
        string model = "american",
        int steps = 120,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>
        {
            $"model={Uri.EscapeDataString(model)}",
            $"steps={Math.Clamp(steps, 10, 1000)}",
        };
        if (spot is > 0)
        {
            query.Add($"spot={spot.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        if (rate is not null)
        {
            query.Add($"rate={rate.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        if (dividend is not null)
        {
            query.Add($"dividend={dividend.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        if (volatility is not null)
        {
            query.Add($"vol={volatility.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        return GetJsonAsync(
            $"option/surface/{Uri.EscapeDataString(underlying)}?{string.Join('&', query)}",
            ContractsJsonContext.Default.OptionSurfaceResponseDto,
            cancellationToken);
    }

    public Task<JsonElement> GetReadyzAsync(CancellationToken cancellationToken = default) =>
        GetJsonElementAsync("readyz", cancellationToken);

    public Task<JsonElement> GetMetricsAsync(CancellationToken cancellationToken = default) =>
        GetJsonElementAsync("metrics", cancellationToken);

    public Task<JsonElement> GetTickCacheStatusAsync(CancellationToken cancellationToken = default) =>
        GetJsonElementAsync("tick-cache/status", cancellationToken);

    public Task<JsonElement> GetKlineCacheStatusAsync(CancellationToken cancellationToken = default) =>
        GetJsonElementAsync("kline-cache/status", cancellationToken);

    private async Task<JsonElement> GetJsonElementAsync(
        string relative,
        CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildUri(relative), cancellationToken)
            .ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using var errorDocument = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var message = errorDocument.RootElement.TryGetProperty("error", out var error)
                ? error.GetString()
                : response.ReasonPhrase;
            throw new TqSdkHttpException(response.StatusCode, message ?? "request failed");
        }
        using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return document.RootElement.Clone();
    }

    private async Task<T> GetJsonAsync<T>(
        string relative,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildUri(relative), cancellationToken)
            .ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var message = document.RootElement.TryGetProperty("error", out var error)
                ? error.GetString()
                : response.ReasonPhrase;
            throw new TqSdkHttpException(response.StatusCode, message ?? "request failed");
        }

        var value = await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken)
            .ConfigureAwait(false);
        return value ?? throw new TqSdkHttpException(response.StatusCode, "empty response");
    }

    private Uri BuildUri(string relative)
    {
        var basePath = _options.BaseUri.AbsolutePath.TrimEnd('/');
        var queryIndex = relative.IndexOf('?', StringComparison.Ordinal);
        var path = queryIndex < 0 ? relative : relative[..queryIndex];
        var query = queryIndex < 0 ? "" : relative[(queryIndex + 1)..];
        var builder = new UriBuilder(_options.BaseUri)
        {
            Path = $"{basePath}/{path}",
            Query = query,
        };
        return builder.Uri;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}

public sealed class TqSdkHttpException(System.Net.HttpStatusCode statusCode, string message)
    : Exception(message)
{
    public System.Net.HttpStatusCode StatusCode { get; } = statusCode;
}
