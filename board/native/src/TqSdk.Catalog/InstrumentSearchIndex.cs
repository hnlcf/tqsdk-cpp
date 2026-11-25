using System.Text;
using TqSdk.Contracts;
using TinyPinyin;

namespace TqSdk.Catalog;

public sealed record InstrumentSearchResult(
    InstrumentDto Instrument,
    int Score,
    string MatchedField);

/// <summary>
/// Immutable in-memory catalog index. The full active catalog is ~28k entries;
/// searching is a linear scan with cheap prefix/substring checks and a bounded
/// edit-distance fallback for short typo queries.
/// </summary>
public sealed class InstrumentSearchIndex
{
    private static readonly IReadOnlyDictionary<string, string> ProductAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["rb"] = "螺纹钢",
            ["hc"] = "热卷",
            ["i"] = "铁矿石",
            ["j"] = "焦炭",
            ["jm"] = "焦煤",
            ["m"] = "豆粕",
            ["y"] = "豆油",
            ["p"] = "棕榈油",
            ["c"] = "玉米",
            ["cs"] = "玉米淀粉",
            ["a"] = "豆一",
            ["b"] = "豆二",
            ["l"] = "塑料",
            ["v"] = "PVC",
            ["pp"] = "聚丙烯",
            ["eg"] = "乙二醇",
            ["eb"] = "苯乙烯",
            ["pg"] = "液化石油气",
            ["fu"] = "燃料油",
            ["bu"] = "沥青",
            ["ru"] = "橡胶",
            ["sp"] = "纸浆",
            ["SA"] = "纯碱",
            ["FG"] = "玻璃",
            ["UR"] = "尿素",
            ["TA"] = "PTA",
            ["MA"] = "甲醇",
            ["SR"] = "白糖",
            ["CF"] = "棉花",
            ["CY"] = "棉纱",
            ["AP"] = "苹果",
            ["CJ"] = "红枣",
            ["PK"] = "花生",
            ["LH"] = "生猪",
            ["IF"] = "沪深300",
            ["IH"] = "上证50",
            ["IC"] = "中证500",
            ["IM"] = "中证1000",
            ["TS"] = "2年期国债",
            ["TF"] = "5年期国债",
            ["T"] = "10年期国债",
            ["TL"] = "30年期国债",
            ["au"] = "黄金",
            ["ag"] = "白银",
            ["cu"] = "铜",
            ["al"] = "铝",
            ["zn"] = "锌",
            ["pb"] = "铅",
            ["ni"] = "镍",
            ["sn"] = "锡",
            ["ss"] = "不锈钢",
            ["ao"] = "氧化铝",
            ["si"] = "工业硅",
            ["lc"] = "碳酸锂",
        };

    private readonly Entry[] _entries;

    private InstrumentSearchIndex(Entry[] entries)
    {
        _entries = entries;
    }

    public int Count => _entries.Length;

    public static InstrumentSearchIndex Build(
        IEnumerable<InstrumentDto> instruments,
        bool includeExpired = false)
    {
        var entries = new List<Entry>();
        foreach (var instrument in instruments)
        {
            if (string.IsNullOrWhiteSpace(instrument.InstrumentId)) continue;
            if (!includeExpired && instrument.Expired) continue;
            entries.Add(Entry.Create(instrument));
        }
        return new InstrumentSearchIndex(entries.ToArray());
    }

    public IReadOnlyList<InstrumentSearchResult> Search(
        string? query,
        int limit = 50,
        string? exchange = null,
        string? className = null)
    {
        if (limit <= 0) return [];
        var needle = Normalize(query);
        if (needle.Length == 0) return [];

        var normalizedExchange = Normalize(exchange);
        var normalizedClass = Normalize(className);
        var results = new List<InstrumentSearchResult>();
        foreach (var entry in _entries)
        {
            if (normalizedExchange.Length > 0
                && !entry.Instrument.ExchangeId.Equals(exchange, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (normalizedClass.Length > 0
                && !entry.Instrument.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = Score(entry, needle);
            if (match.Score <= 0) continue;
            results.Add(new InstrumentSearchResult(entry.Instrument, match.Score, match.Field));
        }

        results.Sort(static (left, right) =>
        {
            var score = right.Score.CompareTo(left.Score);
            if (score != 0) return score;
            var classRank = ClassRank(left.Instrument).CompareTo(ClassRank(right.Instrument));
            if (classRank != 0) return classRank;
            var id = string.Compare(left.Instrument.InstrumentId, right.Instrument.InstrumentId, StringComparison.Ordinal);
            return id != 0 ? id : left.Instrument.InstrumentId.Length.CompareTo(right.Instrument.InstrumentId.Length);
        });

        if (results.Count > limit) results.RemoveRange(limit, results.Count - limit);
        return results;
    }

    private static (int Score, string Field) Score(Entry entry, string needle)
    {
        if (entry.InstrumentId == needle) return (10_000, "instrument_id");
        if (entry.InsId == needle) return (9_700, "ins_id");
        if (entry.ProductId == needle || entry.Product == needle) return (9_400, "product");
        if (entry.Name == needle) return (9_100, "name");

        if (entry.InstrumentId.StartsWith(needle, StringComparison.Ordinal))
            return (8_500 - LengthPenalty(entry.InstrumentId, needle), "instrument_id");
        if (entry.InsId.StartsWith(needle, StringComparison.Ordinal))
            return (8_200 - LengthPenalty(entry.InsId, needle), "ins_id");
        if (entry.ProductId.StartsWith(needle, StringComparison.Ordinal))
            return (7_900 - LengthPenalty(entry.ProductId, needle), "product_id");
        if (entry.ProductName.StartsWith(needle, StringComparison.Ordinal))
            return (7_600 - LengthPenalty(entry.ProductName, needle), "product_name");
        if (entry.Name.StartsWith(needle, StringComparison.Ordinal))
            return (7_300 - LengthPenalty(entry.Name, needle), "name");

        if (entry.InstrumentId.Contains(needle, StringComparison.Ordinal)) return (6_800, "instrument_id");
        if (entry.InsId.Contains(needle, StringComparison.Ordinal)) return (6_500, "ins_id");
        if (entry.ProductId.Contains(needle, StringComparison.Ordinal)) return (6_200, "product_id");
        if (entry.Name.Contains(needle, StringComparison.Ordinal)) return (5_900, "name");

        if (entry.Pinyin.StartsWith(needle, StringComparison.Ordinal))
            return (5_600 - LengthPenalty(entry.Pinyin, needle), "pinyin");
        if (entry.Initials.StartsWith(needle, StringComparison.Ordinal))
            return (5_300 - LengthPenalty(entry.Initials, needle), "initials");
        if (entry.AliasPinyin.StartsWith(needle, StringComparison.Ordinal))
            return (5_800 - LengthPenalty(entry.AliasPinyin, needle), "alias_pinyin");
        if (entry.AliasInitials.StartsWith(needle, StringComparison.Ordinal))
            return (5_600 - LengthPenalty(entry.AliasInitials, needle), "alias_initials");
        if (entry.Pinyin.Contains(needle, StringComparison.Ordinal)) return (4_900, "pinyin");
        if (entry.Initials.Contains(needle, StringComparison.Ordinal)) return (4_600, "initials");
        if (entry.AliasPinyin.Contains(needle, StringComparison.Ordinal)) return (4_400, "alias_pinyin");
        if (entry.AliasInitials.Contains(needle, StringComparison.Ordinal)) return (4_200, "alias_initials");

        if (needle.Length >= 4)
        {
            var maxDistance = needle.Length >= 8 ? 2 : 1;
            var insDistance = DamerauLevenshtein(needle, entry.InsId, maxDistance);
            if (insDistance <= maxDistance) return (4_000 - insDistance * 500, "ins_id~");
            var productDistance = DamerauLevenshtein(needle, entry.ProductId, maxDistance);
            if (productDistance <= maxDistance) return (3_600 - productDistance * 500, "product_id~");
            var initialsDistance = DamerauLevenshtein(needle, entry.Initials, maxDistance);
            if (initialsDistance <= maxDistance) return (3_200 - initialsDistance * 500, "initials~");
        }

        return (0, "");
    }

    private static int LengthPenalty(string field, string needle) =>
        Math.Min(500, Math.Max(0, field.Length - needle.Length) * 10);

    private static int ClassRank(InstrumentDto instrument) => instrument.ClassName switch
    {
        "FUTURE" => 0,
        "OPTION" => 1,
        _ => 2,
    };

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.Trim().ToUpperInvariant())
        {
            if (char.IsWhiteSpace(character) || character is '-' or '_' or '/')
            {
                continue;
            }
            builder.Append(character);
        }
        return builder.ToString();
    }

    internal static int DamerauLevenshtein(string left, string right, int maxDistance)
    {
        if (left == right) return 0;
        if (Math.Abs(left.Length - right.Length) > maxDistance) return maxDistance + 1;
        if (left.Length == 1 || right.Length == 1) return Math.Min(left.Length, right.Length);

        var previousPrevious = new int[right.Length + 1];
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) previous[j] = j;

        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            var rowMin = current[0];
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                var value = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
                if (i > 1 && j > 1
                    && left[i - 1] == right[j - 2]
                    && left[i - 2] == right[j - 1])
                {
                    value = Math.Min(value, previousPrevious[j - 2] + 1);
                }
                current[j] = value;
                rowMin = Math.Min(rowMin, value);
            }
            if (rowMin > maxDistance) return maxDistance + 1;
            (previousPrevious, previous, current) = (previous, current, previousPrevious);
        }
        return previous[right.Length];
    }

    private sealed record Entry(
        InstrumentDto Instrument,
        string InstrumentId,
        string InsId,
        string Product,
        string ProductId,
        string ProductName,
        string Name,
        string Pinyin,
        string Initials,
        string AliasPinyin,
        string AliasInitials)
    {
        public static Entry Create(InstrumentDto instrument)
        {
            var product = Normalize(instrument.Product);
            var productId = Normalize(instrument.ProductId);
            var productName = Normalize(instrument.ProductName);
            var name = Normalize(instrument.Name);
            var pinyin = Normalize(PinyinHelper.GetPinyin(instrument.Name, ""));
            var initials = Normalize(PinyinHelper.GetPinyinInitials(instrument.Name));
            var alias = ProductAliases.GetValueOrDefault(productId, "");
            var contractDigits = new string(Normalize(instrument.InsId).Where(char.IsDigit).ToArray());
            var aliasPinyin = alias.Length == 0
                ? ""
                : Normalize(PinyinHelper.GetPinyin(alias, "") + contractDigits);
            var aliasInitials = alias.Length == 0
                ? ""
                : Normalize(PinyinHelper.GetPinyinInitials(alias) + contractDigits);
            return new Entry(
                instrument,
                Normalize(instrument.InstrumentId),
                Normalize(instrument.InsId),
                product,
                productId,
                productName,
                name,
                pinyin,
                initials,
                aliasPinyin,
                aliasInitials);
        }
    }
}
