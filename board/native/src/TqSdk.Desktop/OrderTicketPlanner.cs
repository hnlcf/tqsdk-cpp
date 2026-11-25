namespace TqSdk.Desktop;

/// <summary>
/// 三键下单的纯逻辑：平仓方向/今昨仓规划，以及限价/对价/市价解析。
/// 不依赖 UI 或交易客户端，便于单元测试。
/// </summary>
internal static class OrderTicketPlanner
{
    public const int LimitMode = 0;
    public const int CounterpartyMode = 1;
    public const int MarketMode = 2;

    public static (string Offset, long Volume) PlanClose(
        bool isShfe,
        long requested,
        long today,
        long yesterday,
        long total)
    {
        requested = Math.Max(1, requested);
        if (!isShfe)
        {
            var volume = Math.Clamp(requested, 1, Math.Max(0, total));
            return ("CLOSE", volume);
        }
        if (today >= requested) return ("CLOSETODAY", requested);
        if (yesterday >= requested) return ("CLOSEYESTERDAY", requested);
        return today >= yesterday
            ? ("CLOSETODAY", Math.Max(0, today))
            : ("CLOSEYESTERDAY", Math.Max(0, yesterday));
    }

    /// <summary>
    /// 返回 node 使用的 price_type 与实际 limit_price；对价缺失时返回 null。
    /// 市价统一使用 node 的 ANY 枚举，交给 OrderNormalizer 转成交易所指令。
    /// </summary>
    public static (string PriceType, double Price)? ResolvePrice(
        int mode,
        string direction,
        double? bidPrice1,
        double? askPrice1,
        double limitPrice)
    {
        if (mode == MarketMode) return ("ANY", 0);
        if (mode == CounterpartyMode)
        {
            var price = direction == "BUY" ? askPrice1 : bidPrice1;
            return price is > 0 ? ("LIMIT", price.Value) : null;
        }
        return limitPrice > 0 ? ("LIMIT", limitPrice) : null;
    }
}
