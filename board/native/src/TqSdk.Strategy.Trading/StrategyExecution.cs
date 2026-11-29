using System.Text.Json;
using System.Text.Json.Serialization;
using TqSdk.Strategy.Contracts;

namespace TqSdk.Strategy.Trading;

public enum StrategyExecutionMode
{
    Shadow,
    Sim,
    Live,
}

/// <summary>策略实际执行配置；账户、方向和单笔手数上限由客户端统一约束。</summary>
public sealed record StrategyExecutionSettings
{
    public StrategyExecutionMode Mode { get; init; } = StrategyExecutionMode.Shadow;
    public string? AccountId { get; init; }
    public int MaxPosition { get; init; } = 1;
    public bool AllowShort { get; init; } = true;
    public double PriceOffsetTicks { get; init; } = 1;
}

/// <summary>客户端发给交易网关的一张策略委托；不含任何策略私有状态。</summary>
public sealed record StrategyOrderRequest(
    string Symbol,
    string Direction,
    string Offset,
    long Volume,
    double LimitPrice);

public interface IStrategyOrderSink
{
    Task<long> GetNetPositionAsync(
        string accountId,
        string symbol,
        CancellationToken cancellationToken = default);

    Task<string?> PlaceOrderAsync(
        string accountId,
        StrategyOrderRequest order,
        CancellationToken cancellationToken = default);

    Task CancelAllAsync(
        string accountId,
        string symbol,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 一条策略委托的持久化记录。Pending 表示已落盘但未收到网关确认；客户端重启后
/// 不会盲目重发，而是保留为待人工核对，防止重复下单。
/// </summary>
public sealed record StrategyExecutionRecord
{
    public string Key { get; init; } = "";
    public string StrategyId { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string Mode { get; init; } = "";
    public long TimeMs { get; init; }
    public string Symbol { get; init; } = "";
    public string Side { get; init; } = "";
    public string Offset { get; init; } = "";
    public long Quantity { get; init; }
    public double LimitPrice { get; init; }
    public string Status { get; init; } = "Pending";
    public string? OrderId { get; init; }
    public string? Error { get; init; }
    public string? Reason { get; init; }

    public bool IsBuy => string.Equals(Side, "BUY", StringComparison.Ordinal);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StrategyExecutionJournalDocument))]
internal partial class StrategyExecutionJsonContext : JsonSerializerContext;

internal sealed class StrategyExecutionJournalDocument
{
    public List<StrategyExecutionRecord> Records { get; init; } = [];
}

/// <summary>
/// 策略执行幂等日志。按 strategy + symbol + bar + intent + leg 生成 key；
/// 同一 key 只提交一次。Pending 跨进程保留，避免崩溃后重复报单。
/// </summary>
public sealed class StrategyExecutionJournal
{
    private const int MaxRecords = 20_000;
    private readonly object _gate = new();
    private readonly Dictionary<string, StrategyExecutionRecord> _records =
        new(StringComparer.Ordinal);
    private readonly string? _path;

    public StrategyExecutionJournal(string? path = null)
    {
        _path = path;
        Load();
    }

    public string? Path => _path;

    public bool TryBegin(StrategyExecutionRecord record)
    {
        lock (_gate)
        {
            if (_records.ContainsKey(record.Key)) return false;
            _records[record.Key] = record;
            Trim();
            SaveLocked();
            return true;
        }
    }

    public StrategyExecutionRecord? Find(string key)
    {
        lock (_gate) return _records.GetValueOrDefault(key);
    }

    public void Update(string key, string status, string? orderId = null, string? error = null)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(key, out var record)) return;
            _records[key] = record with
            {
                Status = status,
                OrderId = orderId ?? record.OrderId,
                Error = error,
            };
            SaveLocked();
        }
    }

    public IReadOnlyList<StrategyExecutionRecord> Recent(int count = 200)
    {
        lock (_gate)
        {
            return _records.Values
                .OrderByDescending(record => record.TimeMs)
                .Take(Math.Clamp(count, 1, 2_000))
                .ToArray();
        }
    }

    private void Load()
    {
        if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path)) return;
        try
        {
            var document = JsonSerializer.Deserialize(
                File.ReadAllText(_path),
                StrategyExecutionJsonContext.Default.StrategyExecutionJournalDocument);
            foreach (var record in document?.Records ?? [])
            {
                if (!string.IsNullOrWhiteSpace(record.Key)) _records[record.Key] = record;
            }
        }
        catch
        {
            // 损坏的执行日志不应阻塞策略启动；保留空日志并继续 fail-closed。
            _records.Clear();
        }
    }

    private void SaveLocked()
    {
        if (string.IsNullOrWhiteSpace(_path)) return;
        try
        {
            var directory = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = _path + ".tmp";
            var json = JsonSerializer.Serialize(
                new StrategyExecutionJournalDocument
                {
                    Records = _records.Values.OrderBy(record => record.TimeMs).ToList(),
                },
                StrategyExecutionJsonContext.Default.StrategyExecutionJournalDocument);
            File.WriteAllText(temporary, json);
            File.Move(temporary, _path, overwrite: true);
        }
        catch
        {
            // 日志写失败时保留内存状态；下一次策略 bar 仍会按内存 key 去重。
        }
    }

    private void Trim()
    {
        if (_records.Count <= MaxRecords) return;
        foreach (var key in _records
                     .OrderBy(pair => pair.Value.TimeMs)
                     .Take(_records.Count - MaxRecords)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _records.Remove(key);
        }
    }
}

/// <summary>
/// 把策略的 TargetPosition/Open/Close 意图转换为客户端委托。真正的账户、风控、
/// 报单和柜台规则由 IStrategyOrderSink 与 node 负责。
/// </summary>
public sealed class StrategyExecutionEngine
{
    private readonly StrategyExecutionJournal _journal;

    public StrategyExecutionEngine(StrategyExecutionJournal journal) => _journal = journal;

    public async Task<IReadOnlyList<StrategyExecutionRecord>> ExecuteAsync(
        string strategyId,
        StrategyExecutionSettings settings,
        string accountId,
        IReadOnlyList<StrategyIntent> intents,
        string fallbackSymbol,
        long timeMs,
        double lastPrice,
        double priceTick,
        int priceDecimals,
        IStrategyOrderSink sink,
        CancellationToken cancellationToken = default)
    {
        if (settings.Mode == StrategyExecutionMode.Shadow)
        {
            return [];
        }
        var records = new List<StrategyExecutionRecord>();
        var positions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (intent, intentIndex) in intents.Select((value, index) => (value, index)))
        {
            var symbol = string.IsNullOrWhiteSpace(intent.Symbol) ? fallbackSymbol : intent.Symbol.Trim();
            if (string.IsNullOrWhiteSpace(symbol)) continue;
            if (!positions.TryGetValue(symbol, out var current))
            {
                try
                {
                    current = await sink.GetNetPositionAsync(accountId, symbol, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    records.Add(Record(
                        strategyId, settings, accountId, timeMs, symbol, intentIndex,
                        "BUY", "OPEN", 0, lastPrice, "Failed", null,
                        "读取账户持仓失败: " + exception.Message, intent.Reason));
                    break;
                }
                positions[symbol] = current;
            }
            if (intent.Kind == StrategyIntentKind.CancelAll)
            {
                var cancelKey = $"{strategyId}|{accountId}|{symbol}|{timeMs}|{intentIndex}|cancel";
                var cancelRecord = Record(
                    strategyId, settings, accountId, timeMs, symbol, intentIndex,
                    "BUY", "OPEN", 0, lastPrice, "Pending", null, null, intent.Reason);
                cancelRecord = cancelRecord with { Key = cancelKey };
                if (!_journal.TryBegin(cancelRecord))
                {
                    records.Add(Existing(cancelRecord, _journal.Find(cancelRecord.Key)));
                    continue;
                }
                try
                {
                    await sink.CancelAllAsync(accountId, symbol, cancellationToken)
                        .ConfigureAwait(false);
                    _journal.Update(cancelKey, "Submitted");
                    records.Add(cancelRecord with { Status = "Submitted" });
                }
                catch (Exception exception)
                {
                    _journal.Update(cancelKey, "Failed", error: exception.Message);
                    records.Add(cancelRecord with { Status = "Failed", Error = exception.Message });
                }
                continue;
            }
            if (intent.Kind == StrategyIntentKind.Log) continue;
            if (!double.IsFinite(intent.Quantity))
            {
                records.Add(Record(
                    strategyId, settings, accountId, timeMs, symbol, intentIndex,
                    "BUY", "OPEN", 0, lastPrice, "Skipped", null,
                    "invalid quantity", intent.Reason));
                continue;
            }
            var target = intent.Kind switch
            {
                StrategyIntentKind.TargetPosition => (long)Math.Round(intent.Quantity),
                StrategyIntentKind.Open => current + Math.Max(1, (long)Math.Round(Math.Abs(intent.Quantity))),
                StrategyIntentKind.Close => 0L,
                _ => current,
            };
            if (settings.MaxPosition > 0)
            {
                target = Math.Clamp(target, -settings.MaxPosition, settings.MaxPosition);
            }
            if (!settings.AllowShort) target = Math.Max(0, target);
            var delta = target - current;
            if (delta == 0)
            {
                records.Add(Record(
                    strategyId, settings, accountId, timeMs, symbol, intentIndex,
                    "BUY", "OPEN", 0, lastPrice, "Skipped", null,
                    $"持仓已是 {current}", intent.Reason));
                continue;
            }
            var side = delta > 0 ? "BUY" : "SELL";
            var closeQuantity = 0L;
            if ((current > 0 && delta < 0) || (current < 0 && delta > 0))
            {
                closeQuantity = Math.Min(Math.Abs(current), Math.Abs(delta));
            }
            var openQuantity = Math.Abs(delta) - closeQuantity;
            var tick = double.IsFinite(priceTick) && priceTick > 0 ? priceTick : 0.01;
            var offsetTicks = Math.Max(0, settings.PriceOffsetTicks);
            var limitPrice = side == "BUY"
                ? lastPrice + tick * offsetTicks
                : lastPrice - tick * offsetTicks;
            limitPrice = Math.Round(limitPrice, Math.Clamp(priceDecimals, 0, 8));
            var legs = new List<(string Offset, long Quantity)>();
            if (closeQuantity > 0) legs.Add(("CLOSE", closeQuantity));
            if (openQuantity > 0) legs.Add(("OPEN", openQuantity));
            foreach (var (leg, legIndex) in legs.Select((value, index) => (value, index)))
            {
                var key = $"{strategyId}|{accountId}|{symbol}|{timeMs}|{intentIndex}|{leg.Offset}|{legIndex}";
                var record = Record(
                    strategyId, settings, accountId, timeMs, symbol, intentIndex,
                    side, leg.Offset, leg.Quantity, limitPrice, "Pending", null, null,
                    intent.Reason) with
                { Key = key };
                if (!_journal.TryBegin(record))
                {
                    records.Add(Existing(record, _journal.Find(record.Key)));
                    continue;
                }
                try
                {
                    var orderId = await sink.PlaceOrderAsync(
                        accountId,
                        new StrategyOrderRequest(
                            symbol, side, leg.Offset, leg.Quantity, limitPrice),
                        cancellationToken).ConfigureAwait(false);
                    _journal.Update(key, "Submitted", orderId);
                    records.Add(record with { Status = "Submitted", OrderId = orderId });
                    current += side == "BUY" ? leg.Quantity : -leg.Quantity;
                    positions[symbol] = current;
                }
                catch (Exception exception)
                {
                    _journal.Update(key, "Failed", error: exception.Message);
                    records.Add(record with { Status = "Failed", Error = exception.Message });
                    break;
                }
            }
        }
        return records;
    }

    private static StrategyExecutionRecord Existing(
        StrategyExecutionRecord requested,
        StrategyExecutionRecord? existing)
    {
        return requested with
        {
            Status = "Duplicate",
            Error = existing is null
                ? "同一策略 bar 的委托已存在，未重复提交"
                : $"同一策略 bar 的委托已存在（{existing.Status}），未重复提交",
            OrderId = existing?.OrderId,
        };
    }

    private static StrategyExecutionRecord Record(
        string strategyId,
        StrategyExecutionSettings settings,
        string accountId,
        long timeMs,
        string symbol,
        int intentIndex,
        string direction,
        string offset,
        long quantity,
        double limitPrice,
        string status,
        string? orderId,
        string? error,
        string? reason)
    {
        return new StrategyExecutionRecord
        {
            Key = $"{strategyId}|{accountId}|{symbol}|{timeMs}|{intentIndex}",
            StrategyId = strategyId,
            AccountId = accountId,
            Mode = settings.Mode.ToString(),
            TimeMs = timeMs,
            Symbol = symbol,
            Side = direction,
            Offset = offset,
            Quantity = quantity,
            LimitPrice = limitPrice,
            Status = status,
            OrderId = orderId,
            Error = error,
            Reason = reason,
        };
    }
}
