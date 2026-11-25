using System.Net.Http.Headers;
using System.Text.Json;
using TqSdk.Contracts;

namespace TqSdk.MarketData.Client;

public sealed class TqSdkRestClient : IDisposable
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

        return await JsonSerializer
            .DeserializeAsync(stream, ContractsJsonContext.Default.KlineResponseDto, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new TqSdkHttpException(response.StatusCode, "empty kline response");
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
