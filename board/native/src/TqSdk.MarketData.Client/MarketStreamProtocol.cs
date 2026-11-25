using System.Text.Json;
using TqSdk.Contracts;

namespace TqSdk.MarketData.Client;

public static class MarketStreamProtocol
{
    public static IReadOnlyDictionary<string, QuoteDto> ParseQuotes(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("quotes", out var quotes)
            || quotes.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, QuoteDto>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, QuoteDto>(StringComparer.Ordinal);
        foreach (var property in quotes.EnumerateObject())
        {
            var quote = property.Value.Deserialize(ContractsJsonContext.Default.QuoteDto);
            if (quote is not null) result[property.Name] = quote;
        }
        return result;
    }

    public static TradingDataDto? ParseTradingData(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        var hasTrading = data.TryGetProperty("account", out _)
            || data.TryGetProperty("positions", out _)
            || data.TryGetProperty("orders", out _)
            || data.TryGetProperty("trades", out _);
        return hasTrading
            ? data.Deserialize(ContractsJsonContext.Default.TradingDataDto)
            : null;
    }
}
