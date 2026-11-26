using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>组合下单需要的最小腿信息；与 UI 行模型解耦，便于单测。</summary>
internal readonly record struct OptionComboLeg(string InstrumentId, bool IsLong, int Quantity);

/// <summary>
/// 把期权组合腿转换为多笔开仓报单：买入腿以卖一价报 BEST，卖出腿以买一价报 BEST。
/// 只负责规划，不发送任何请求；缺交易所或盘口价格时整组拒绝，避免只成交半组。
/// </summary>
internal static class OptionComboOrderPlanner
{
    internal sealed record Plan(IReadOnlyList<InsertOrderRequestDto> Orders, string? Error);

    public static Plan Build(
        IReadOnlyList<OptionComboLeg> legs,
        Func<string, QuoteSnapshot?> quoteLookup,
        Func<string, string?> exchangeLookup)
    {
        if (legs.Count == 0) return new Plan([], "请先勾选期权组合");

        var orders = new List<InsertOrderRequestDto>(legs.Count);
        foreach (var leg in legs)
        {
            var exchange = exchangeLookup(leg.InstrumentId);
            if (string.IsNullOrWhiteSpace(exchange))
            {
                return new Plan([], $"{leg.InstrumentId} 缺少交易所信息");
            }
            var quote = quoteLookup(leg.InstrumentId);
            var price = leg.IsLong
                ? quote?.AskPrice1 ?? quote?.LastPrice
                : quote?.BidPrice1 ?? quote?.LastPrice;
            if (price is not > 0)
            {
                return new Plan([], $"{leg.InstrumentId} 缺少盘口价格");
            }
            orders.Add(new InsertOrderRequestDto
            {
                InstrumentId = leg.InstrumentId,
                ExchangeId = exchange,
                Direction = leg.IsLong ? "BUY" : "SELL",
                Offset = "OPEN",
                PriceType = "BEST",
                LimitPrice = price.Value,
                TimeCond = "GFD",
                VolumeCond = "ANY",
                Advanced = "NONE",
                Volume = Math.Clamp(leg.Quantity, 1, 999),
            });
        }
        return new Plan(orders, null);
    }
}
