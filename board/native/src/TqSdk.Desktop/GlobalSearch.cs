using TqSdk.Catalog;

namespace TqSdk.Desktop;

/// <summary>全局搜索命中的目标类型；命令与合约共用同一个下拉框。</summary>
internal enum GlobalSearchRoute
{
    Instrument,
    TradePage,
    OptionsPage,
    AccountManager,
    AccountSummary,
    Settlement,
    Transfer,
}

/// <summary>
/// 全局搜索下拉项。Title/Subtitle/Tag 直接给 XAML 绑定，Instrument 仅合约项存在。
/// </summary>
internal sealed record GlobalSearchEntry(
    string Title,
    string Subtitle,
    string Tag,
    GlobalSearchRoute Route,
    InstrumentSearchResult? Instrument = null)
{
    public bool IsCommand => Instrument is null;

    public static GlobalSearchEntry FromInstrument(InstrumentSearchResult result)
    {
        var instrument = result.Instrument;
        var subtitle = string.IsNullOrWhiteSpace(instrument.Name)
            ? instrument.InstrumentId
            : instrument.Name;
        var tag = string.IsNullOrWhiteSpace(instrument.ProductName)
            ? instrument.ExchangeId
            : instrument.ProductName;
        return new GlobalSearchEntry(
            instrument.InstrumentId,
            subtitle,
            tag,
            GlobalSearchRoute.Instrument,
            result);
    }
}

/// <summary>
/// 全局搜索的命令词表：输入“账户/结算/转账/期权”等关键词即可直达对应页面或窗口，
/// 其余输入仍按合约目录检索。命令项排在合约项之前。
/// </summary>
internal static class GlobalSearchCatalog
{
    private sealed record Command(
        GlobalSearchRoute Route,
        string Title,
        string Subtitle,
        string[] Keywords);

    private static readonly Command[] Commands =
    [
        new(GlobalSearchRoute.AccountManager,
            "账户管理",
            "增删账户、连接状态与账户切换",
            ["账户", "账户管理", "资金账户", "account", "accounts", "vault"]),
        new(GlobalSearchRoute.AccountSummary,
            "资金汇总",
            "多账户权益、持仓与净敞口汇总",
            ["汇总", "资金汇总", "账户汇总", "summary", "资金"]),
        new(GlobalSearchRoute.Settlement,
            "结算单",
            "查询/确认交易日结算单并归档",
            ["结算", "结算单", "settlement", "对账"]),
        new(GlobalSearchRoute.Transfer,
            "银期转账",
            "银行与期货账户之间转入/转出",
            ["转账", "银期", "银期转账", "出入金", "transfer"]),
        new(GlobalSearchRoute.OptionsPage, "期权", "期权链、T 型报价与收益曲线", ["期权", "options", "option"]),
        new(GlobalSearchRoute.TradePage, "交易页", "图表、下单板与成交明细", ["交易", "图表", "下单", "trade", "chart", "order"]),
    ];

    /// <summary>把查询与命令词表匹配；纯 ASCII 查询要求前缀命中，避免单字母误吞合约代码。</summary>
    public static IReadOnlyList<GlobalSearchEntry> MatchCommands(string? query, int limit = 4)
    {
        var value = query?.Trim() ?? "";
        if (value.Length == 0 || limit <= 0) return [];
        var ascii = value.All(character => char.IsAscii(character));
        if (ascii && value.Length < 2) return [];
        var matches = new List<GlobalSearchEntry>();
        foreach (var command in Commands)
        {
            if (!command.Keywords.Any(keyword => Matches(value, keyword, ascii))) continue;
            matches.Add(new GlobalSearchEntry(
                command.Title,
                command.Subtitle,
                "功能",
                command.Route));
            if (matches.Count >= limit) break;
        }
        return matches;
    }

    private static bool Matches(string query, string keyword, bool ascii)
    {
        if (ascii)
        {
            return keyword.StartsWith(query, StringComparison.OrdinalIgnoreCase);
        }
        return keyword.Contains(query, StringComparison.Ordinal)
               || query.Contains(keyword, StringComparison.Ordinal);
    }
}
