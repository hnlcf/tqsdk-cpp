namespace TqSdk.Desktop;

/// <summary>
/// 三键下单的平仓规划：纯函数，便于测试，不依赖 UI/交易客户端。
/// SHFE/INE 区分平今/平昨；其他交易所统一用 CLOSE。
/// </summary>
internal static class OrderTicketPlanner
{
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
}
