namespace TqSdk.MarketData.Client;

public sealed record TqSdkConnectionOptions
{
    public Uri BaseUri { get; init; } = new("http://127.0.0.1:18081");
    public string? Token { get; init; }
    public string? Account { get; init; }

    public Uri BuildWebSocketUri()
    {
        var builder = new UriBuilder(BaseUri)
        {
            Scheme = BaseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = CombinePath(BaseUri.AbsolutePath, "/stream"),
            Query = BuildQuery(),
        };
        return builder.Uri;
    }

    private string BuildQuery()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Account))
        {
            parts.Add($"account={Uri.EscapeDataString(Account)}");
        }
        parts.Add("encoding=json");
        if (!string.IsNullOrWhiteSpace(Token))
        {
            parts.Add($"token={Uri.EscapeDataString(Token)}");
        }
        return string.Join('&', parts);
    }

    private static string CombinePath(string basePath, string leaf)
    {
        var prefix = basePath.TrimEnd('/');
        return string.IsNullOrEmpty(prefix) ? leaf : $"{prefix}{leaf}";
    }
}
