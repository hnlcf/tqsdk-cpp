using TqSdk.Contracts;

namespace TqSdk.Desktop;

/// <summary>合约列表页的第一层分类。</summary>
internal enum ContractScope
{
    All,
    Main,
    Index,
    Exchange,
}

/// <summary>
/// 合约列表页的纯过滤逻辑：全部 / 主连 / 指数 / 交易所 → 品种。
/// 与 UI 解耦，便于单元测试。
/// </summary>
internal static class ContractBrowser
{
    public static string ExchangeLabel(string exchangeId) => exchangeId switch
    {
        "CFFEX" => "中金所",
        "SHFE" => "上期所",
        "DCE" => "大商所",
        "CZCE" => "郑商所",
        "INE" => "能源中心",
        "GFEX" => "广期所",
        _ => exchangeId,
    };

    /// <summary>真实交易所列表；KQ 是主连/指数的合成命名空间，不作为交易所标签。</summary>
    public static IReadOnlyList<string> Exchanges(IEnumerable<InstrumentDto> source) =>
        source
            .Where(IsFuturesContract)
            .Select(item => item.ExchangeId)
            .Where(exchange => !string.IsNullOrWhiteSpace(exchange)
                               && !string.Equals(exchange, "KQ", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(exchange => exchange, StringComparer.Ordinal)
            .ToArray();

    /// <summary>按交易所列出品种；Product 为过滤键，ProductName 为显示名。</summary>
    public static IReadOnlyList<(string Product, string Label)> Products(
        IEnumerable<InstrumentDto> source,
        string exchange)
    {
        return source
            .Where(item => IsFuturesContract(item)
                           && string.Equals(item.ExchangeId, exchange, StringComparison.Ordinal)
                           && !string.IsNullOrWhiteSpace(item.Product))
            .GroupBy(item => item.Product, StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First();
                var label = string.IsNullOrWhiteSpace(first.ProductName)
                    ? first.Product
                    : first.ProductName;
                return (Product: group.Key, Label: label);
            })
            .OrderBy(item => item.Label, StringComparer.Ordinal)
            .ThenBy(item => item.Product, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// 合约列表只展示期货、主连、指数；期权（含 FUTURE_OPTION）、组合、现货、标的指数都不展示。
    /// 大商所的“月均”合约（如 DCE.l2701F，产品名为“月均聚乙烯”）也隐藏，避免品种页被逐月均价合约占满。
    /// 未携带 class 的旧数据按期货处理，保证缓存兼容。
    /// </summary>
    private static bool IsFuturesContract(InstrumentDto instrument)
    {
        var className = instrument.ClassName;
        var futuresClass = string.IsNullOrWhiteSpace(className)
                           || className is "FUTURE" or "FUTURE_CONT" or "FUTURE_INDEX";
        return futuresClass && !IsMonthlyAverage(instrument);
    }

    /// <summary>大商所月度均价合约：Name/ProductName 以“月均”开头。</summary>
    private static bool IsMonthlyAverage(InstrumentDto instrument) =>
        instrument.Name?.StartsWith("月均", StringComparison.Ordinal) == true
        || instrument.ProductName?.StartsWith("月均", StringComparison.Ordinal) == true;

    public static IReadOnlyList<InstrumentDto> Apply(
        IEnumerable<InstrumentDto> source,
        ContractScope scope,
        string? exchange = null,
        string? product = null)
    {
        source = source.Where(IsFuturesContract);
        return scope switch
        {
            ContractScope.Main => source
                .Where(item => item.InstrumentId.StartsWith("KQ.m@", StringComparison.Ordinal))
                .ToArray(),
            ContractScope.Index => source
                .Where(item => item.InstrumentId.StartsWith("KQ.i@", StringComparison.Ordinal))
                .ToArray(),
            ContractScope.Exchange => source
                .Where(item => string.Equals(item.ExchangeId, exchange, StringComparison.Ordinal)
                               && (string.IsNullOrWhiteSpace(product)
                                   || string.Equals(item.Product, product, StringComparison.Ordinal)))
                .ToArray(),
            _ => source as IReadOnlyList<InstrumentDto> ?? source.ToArray(),
        };
    }
}
