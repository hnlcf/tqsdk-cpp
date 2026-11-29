using TqSdk.Strategy.Contracts;

namespace TqSdk.Strategy.Trading;

public enum StrategySessionStatus
{
    Idle,
    Starting,
    Running,
    Stopped,
    Faulted,
}

public sealed record ShadowFill(
    long TimeMs,
    string Symbol,
    bool IsBuy,
    double Quantity,
    double Price,
    double RealizedPnl,
    double Commission,
    string? Reason,
    bool IsClose);

public sealed record ShadowIntentRecord(
    long TimeMs,
    StrategyIntentKind Kind,
    string Symbol,
    double Quantity,
    string? Reason,
    bool Executed,
    string? Note);

public sealed record EquityPoint(
    long TimeMs,
    double Equity,
    double RealizedPnl,
    double Commission);

public readonly record struct StrategyPlotPoint(long TimeMs, double Value);

/// <summary>
/// 本地影子账户：只按最新价和策略意图模拟成交/盈亏，不触碰 node 交易接口。
/// 首版所有成交都按市价、整笔立即成交；滑点/部分成交留给后续 sim 阶段。
/// </summary>
public sealed class ShadowStrategyAccount
{
    private readonly Dictionary<string, double> _positions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _averagePrices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _lastPrices = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly List<ShadowFill> _fills = [];
    private readonly List<EquityPoint> _equity = [];
    private readonly Func<string, double>? _multiplier;
    private double _peakEquity;
    private long _lastEquityTime;

    public ShadowStrategyAccount(
        double initialEquity = 1_000_000,
        double commissionPerLot = 0,
        Func<string, double>? multiplier = null)
    {
        InitialEquity = initialEquity;
        CommissionPerLot = commissionPerLot;
        _multiplier = multiplier;
        Cash = initialEquity;
        _peakEquity = initialEquity;
    }

    public double InitialEquity { get; }
    public double CommissionPerLot { get; }
    public double Cash { get; private set; }
    public double RealizedPnl { get; private set; }
    public double Commission { get; private set; }
    public double MaxDrawdown { get; private set; }
    public IReadOnlyList<ShadowFill> Fills
    {
        get
        {
            lock (_gate) return _fills.ToArray();
        }
    }

    public IReadOnlyList<EquityPoint> EquityCurve
    {
        get
        {
            lock (_gate) return _equity.ToArray();
        }
    }

    public IReadOnlyDictionary<string, double> Positions
    {
        get
        {
            lock (_gate) return new Dictionary<string, double>(_positions, StringComparer.Ordinal);
        }
    }

    public double UnrealizedPnl
    {
        get
        {
            lock (_gate) return UnrealizedPnlLocked();
        }
    }

    private double UnrealizedPnlLocked()
    {
        var total = 0.0;
        foreach (var (symbol, position) in _positions)
        {
            if (Math.Abs(position) < double.Epsilon) continue;
            if (!_lastPrices.TryGetValue(symbol, out var last)) continue;
            var average = _averagePrices.GetValueOrDefault(symbol);
            total += (last - average) * position * Multiplier(symbol);
        }
        return total;
    }

    public double Equity
    {
        get
        {
            lock (_gate) return Cash + UnrealizedPnlLocked();
        }
    }

    public double Position(string symbol)
    {
        lock (_gate) return _positions.GetValueOrDefault(symbol);
    }

    public double LastPrice(string symbol)
    {
        lock (_gate) return _lastPrices.GetValueOrDefault(symbol);
    }

    public double Multiplier(string symbol)
    {
        var value = _multiplier?.Invoke(symbol) ?? 1.0;
        return double.IsFinite(value) && value > 0 ? value : 1.0;
    }

    public void Mark(string symbol, double price, long timeMs)
    {
        lock (_gate) MarkLocked(symbol, price, timeMs);
    }

    private void MarkLocked(string symbol, double price, long timeMs)
    {
        if (!double.IsFinite(price) || price <= 0) return;
        _lastPrices[symbol] = price;
        _lastEquityTime = Math.Max(_lastEquityTime, timeMs);
        UpdateDrawdown();
        AppendEquity(timeMs);
    }

    public ShadowFill? Apply(StrategyIntent intent, long timeMs, out string? note)
    {
        lock (_gate) return ApplyLocked(intent, timeMs, out note);
    }

    private ShadowFill? ApplyLocked(StrategyIntent intent, long timeMs, out string? note)
    {
        note = null;
        if (!double.IsFinite(intent.Quantity))
        {
            note = "invalid quantity";
            return null;
        }
        if (!_lastPrices.TryGetValue(intent.Symbol, out var price) || price <= 0)
        {
            note = "no market price";
            return null;
        }

        var position = Position(intent.Symbol);
        var delta = intent.Kind switch
        {
            StrategyIntentKind.TargetPosition => intent.Quantity - position,
            StrategyIntentKind.Open => Math.Abs(intent.Quantity),
            StrategyIntentKind.Close => -Math.Sign(position) * Math.Min(
                Math.Abs(intent.Quantity), Math.Abs(position)),
            _ => 0,
        };
        if (Math.Abs(delta) < 1e-9)
        {
            note = intent.Kind == StrategyIntentKind.CancelAll ? "cancel-all (shadow)" : "no change";
            return null;
        }

        var commission = Math.Abs(delta) * CommissionPerLot;
        var closesPosition = Math.Abs(position) > 1e-9
                             && Math.Sign(delta) != Math.Sign(position);
        var realized = UpdatePosition(intent.Symbol, delta, price);
        Cash += realized - commission;
        RealizedPnl += realized;
        Commission += commission;
        var fill = new ShadowFill(
            timeMs,
            intent.Symbol,
            delta > 0,
            Math.Abs(delta),
            price,
            realized,
            commission,
            intent.Reason,
            closesPosition);
        _fills.Add(fill);
        UpdateDrawdown();
        AppendEquity(timeMs);
        return fill;
    }

    private double UpdatePosition(string symbol, double delta, double price)
    {
        var position = Position(symbol);
        var average = _averagePrices.GetValueOrDefault(symbol);
        var multiplier = Multiplier(symbol);
        var realized = 0.0;

        if (Math.Abs(position) < 1e-9 || Math.Sign(position) == Math.Sign(delta))
        {
            var newPosition = position + delta;
            average = Math.Abs(position) < 1e-9
                ? price
                : (average * Math.Abs(position) + price * Math.Abs(delta))
                  / Math.Abs(newPosition);
            _positions[symbol] = newPosition;
            _averagePrices[symbol] = average;
            return 0;
        }

        var closing = Math.Min(Math.Abs(delta), Math.Abs(position));
        realized = Math.Sign(position) * closing * (price - average) * multiplier;
        var remainder = position + delta;
        if (Math.Abs(remainder) < 1e-9)
        {
            _positions[symbol] = 0;
            _averagePrices[symbol] = 0;
        }
        else if (Math.Sign(remainder) == Math.Sign(position))
        {
            _positions[symbol] = remainder;
        }
        else
        {
            _positions[symbol] = remainder;
            _averagePrices[symbol] = price;
        }
        return realized;
    }

    private void UpdateDrawdown()
    {
        _peakEquity = Math.Max(_peakEquity, Equity);
        var drawdown = _peakEquity <= 0 ? 0 : (_peakEquity - Equity) / _peakEquity;
        MaxDrawdown = Math.Max(MaxDrawdown, drawdown);
    }

    private void AppendEquity(long timeMs)
    {
        _equity.Add(new EquityPoint(timeMs, Equity, RealizedPnl, Commission));
        if (_equity.Count > 100_000)
        {
            _equity.RemoveRange(0, _equity.Count - 100_000);
        }
    }
}

/// <summary>客户端侧一次策略运行：影子账户 + 意图/日志 + 已处理 bar 游标。</summary>
public sealed class StrategySession
{
    /// <summary>实盘/轮询只保留最近一段 K 线，避免无限增长。</summary>
    public const int LiveBarCapacity = 800;
    /// <summary>回测最多加载的 K 线数；与 <c>TQSDK_BACKTEST_MAX_BARS</c> 的上限一致。</summary>
    public const int BacktestBarCapacity = 200_000;

    private readonly object _gate = new();
    private readonly List<string> _logs = [];
    private readonly List<ShadowIntentRecord> _intents = [];
    private readonly Dictionary<string, long> _lastBarMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<StrategyBar>> _bars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<StrategyPlotPoint>> _plotSeries =
        new(StringComparer.Ordinal);
    private readonly List<StrategyExecutionRecord> _executionRecords = [];
    private readonly Dictionary<string, long> _executionPositions = new(StringComparer.Ordinal);
    private int _barCapacity = LiveBarCapacity;

    public StrategySession(
        StrategyDescriptor descriptor,
        IReadOnlyDictionary<string, double> parameters,
        long periodNs,
        ShadowStrategyAccount? account = null,
        IReadOnlyList<string>? symbols = null,
        StrategyExecutionSettings? execution = null,
        IStrategyOrderSink? orderSink = null)
    {
        Descriptor = descriptor;
        Parameters = new Dictionary<string, double>(parameters, StringComparer.Ordinal);
        PeriodNs = periodNs;
        Account = account ?? new ShadowStrategyAccount();
        Symbols = symbols is { Count: > 0 } ? symbols.ToArray() : descriptor.Symbols;
        Execution = execution ?? new StrategyExecutionSettings();
        OrderSink = orderSink;
    }

    public StrategyDescriptor Descriptor { get; }
    /// <summary>本次运行实际回测的合约；可由工作台覆盖 descriptor 的默认合约。</summary>
    public IReadOnlyList<string> Symbols { get; }
    public Dictionary<string, double> Parameters { get; }
    public long PeriodNs { get; set; }
    public ShadowStrategyAccount Account { get; }
    public StrategySessionStatus Status { get; set; } = StrategySessionStatus.Idle;
    public long StartedAtMs { get; set; }
    public string? LastError { get; set; }
    public StrategyExecutionSettings Execution { get; }
    public IStrategyOrderSink? OrderSink { get; }
    /// <summary>true 表示历史回测；到达数据末尾会自动停止并生成汇总。</summary>
    public bool IsBacktest { get; set; }
    public long? BacktestStartMs { get; set; }
    public long? BacktestEndMs { get; set; }
    public double BacktestProgress { get; set; }
    public BacktestSummary? BacktestSummary { get; set; }
    public IReadOnlyList<string> Logs
    {
        get
        {
            lock (_gate) return _logs.ToArray();
        }
    }

    public IReadOnlyList<ShadowIntentRecord> Intents
    {
        get
        {
            lock (_gate) return _intents.ToArray();
        }
    }

    public IReadOnlyList<StrategyExecutionRecord> ExecutionRecords
    {
        get
        {
            lock (_gate) return _executionRecords.ToArray();
        }
    }

    public IReadOnlyDictionary<string, long> LastBarMs
    {
        get
        {
            lock (_gate) return new Dictionary<string, long>(_lastBarMs, StringComparer.Ordinal);
        }
    }

    public bool IsRunning => Status == StrategySessionStatus.Running;
    public bool IsWarmedUp { get; set; }

    /// <summary>
    /// 每个合约保留的 K 线上限。实盘默认最近 <see cref="LiveBarCapacity"/> 根；
    /// 回测启动时提高到 <see cref="BacktestBarCapacity"/>，否则图表无法回看完整区间。
    /// </summary>
    public int BarCapacity
    {
        get => _barCapacity;
        set => _barCapacity = Math.Max(1, value);
    }

    public long ExecutionPosition(string symbol)
    {
        lock (_gate)
        {
            return _executionPositions.GetValueOrDefault(
                symbol,
                (long)Math.Round(Account.Position(symbol)));
        }
    }

    public void SetExecutionPosition(string symbol, long position)
    {
        lock (_gate) _executionPositions[symbol] = position;
    }

    public IReadOnlyList<StrategyPlotPoint> PlotSeries(string plotId)
    {
        lock (_gate)
        {
            return _plotSeries.TryGetValue(plotId, out var points) ? points.ToArray() : [];
        }
    }

    public void MarkPrice(string symbol, double price, long timeMs) =>
        Account.Mark(symbol, price, timeMs);

    public void ReplaceBars(string symbol, IEnumerable<StrategyBar> bars)
    {
        var capacity = BarCapacity;
        var values = bars.OrderBy(bar => bar.TimeMs).TakeLast(capacity).ToList();
        lock (_gate) _bars[symbol] = values;
    }

    public void AddBar(string symbol, StrategyBar bar)
    {
        lock (_gate)
        {
            if (!_bars.TryGetValue(symbol, out var bars))
            {
                bars = [];
                _bars[symbol] = bars;
            }
            if (bars.Count > 0 && bars[^1].TimeMs >= bar.TimeMs) return;
            bars.Add(bar);
            var capacity = BarCapacity;
            if (bars.Count > capacity) bars.RemoveRange(0, bars.Count - capacity);
        }
    }

    public IReadOnlyList<StrategyBar> Bars(string symbol) => BarsTail(symbol, int.MaxValue);

    /// <summary>复制最近 <paramref name="maxBars"/> 根 bar，避免回测逐根刷新时复制整段历史。</summary>
    public IReadOnlyList<StrategyBar> BarsTail(string symbol, int maxBars)
    {
        lock (_gate)
        {
            if (!_bars.TryGetValue(symbol, out var bars)) return [];
            var count = Math.Min(bars.Count, Math.Max(0, maxBars));
            if (count <= 0) return [];
            if (count == bars.Count) return bars.ToArray();
            var result = new StrategyBar[count];
            bars.CopyTo(bars.Count - count, result, 0, count);
            return result;
        }
    }

    public bool ShouldAcceptBar(string symbol, long timeMs)
    {
        lock (_gate)
        {
            if (_lastBarMs.TryGetValue(symbol, out var previous) && timeMs <= previous) return false;
            _lastBarMs[symbol] = timeMs;
            return true;
        }
    }

    public void Apply(StrategyDecision decision, long timeMs, string fallbackSymbol)
    {
        lock (_gate)
        {
            ApplyPlotsAndLog(decision, timeMs);
            ApplyShadowIntents(decision, timeMs, fallbackSymbol);
        }
    }

    public void ApplyPlotsAndLog(StrategyDecision decision, long timeMs)
    {
        lock (_gate)
        {
            foreach (var sample in decision.Plots ?? [])
            {
                if (string.IsNullOrWhiteSpace(sample.PlotId) || !double.IsFinite(sample.Value))
                {
                    continue;
                }
                if (!_plotSeries.TryGetValue(sample.PlotId, out var points))
                {
                    points = [];
                    _plotSeries[sample.PlotId] = points;
                }
                points.Add(new StrategyPlotPoint(timeMs, sample.Value));
                if (points.Count > 2_000) points.RemoveRange(0, points.Count - 2_000);
            }
            if (!string.IsNullOrWhiteSpace(decision.Log))
            {
                AddLog(timeMs, decision.Log!);
            }
        }
    }

    public void ApplyShadowIntents(StrategyDecision decision, long timeMs, string fallbackSymbol)
    {
        lock (_gate)
        {
            foreach (var intent in decision.Intents)
            {
                var symbol = string.IsNullOrWhiteSpace(intent.Symbol) ? fallbackSymbol : intent.Symbol;
                var normalized = intent with { Symbol = symbol };
                Account.Apply(normalized, timeMs, out var note);
                var executed = note is null && (intent.Kind is StrategyIntentKind.TargetPosition
                    or StrategyIntentKind.Open or StrategyIntentKind.Close);
                AddIntentRecord(new ShadowIntentRecord(
                    timeMs,
                    intent.Kind,
                    symbol,
                    intent.Quantity,
                    intent.Reason,
                    executed,
                    note));
                AddLog(
                    timeMs,
                    $"{intent.Kind} {symbol} qty={intent.Quantity:F2}"
                    + (note is null ? "" : $"，{note}")
                    + (string.IsNullOrWhiteSpace(intent.Reason) ? "" : $"（{intent.Reason}）"));
            }
        }
    }

    public void RecordSuppressedIntents(
        StrategyDecision decision,
        long timeMs,
        string fallbackSymbol,
        string reason)
    {
        lock (_gate)
        {
            foreach (var intent in decision.Intents)
            {
                var symbol = string.IsNullOrWhiteSpace(intent.Symbol) ? fallbackSymbol : intent.Symbol;
                AddIntentRecord(new ShadowIntentRecord(
                    timeMs,
                    intent.Kind,
                    symbol,
                    intent.Quantity,
                    intent.Reason,
                    false,
                    reason));
                AddLog(timeMs, $"{intent.Kind} {symbol} qty={intent.Quantity:F2}，{reason}");
            }
        }
    }

    public void ApplyExecution(
        StrategyDecision decision,
        IReadOnlyList<StrategyExecutionRecord> records,
        long timeMs,
        string fallbackSymbol)
    {
        lock (_gate)
        {
            _executionRecords.AddRange(records);
            if (_executionRecords.Count > 5_000)
            {
                _executionRecords.RemoveRange(0, _executionRecords.Count - 5_000);
            }
            for (var index = 0; index < decision.Intents.Count; index++)
            {
                var intent = decision.Intents[index];
                var symbol = string.IsNullOrWhiteSpace(intent.Symbol) ? fallbackSymbol : intent.Symbol;
                var related = records
                    .Where(record => string.Equals(record.Symbol, symbol, StringComparison.Ordinal)
                                     && record.TimeMs == timeMs)
                    .ToArray();
                var note = related.Length == 0
                    ? "无实际委托"
                    : string.Join(", ", related.Select(record =>
                        $"{record.Side} {record.Offset} {record.Quantity} {record.Status}"
                        + (string.IsNullOrWhiteSpace(record.OrderId) ? "" : $" #{record.OrderId}")
                        + (string.IsNullOrWhiteSpace(record.Error) ? "" : $" ({record.Error})")));
                AddIntentRecord(new ShadowIntentRecord(
                    timeMs,
                    intent.Kind,
                    symbol,
                    intent.Quantity,
                    intent.Reason,
                    related.Any(record => record.Status is "Submitted" or "Pending"),
                    note));
                AddLog(
                    timeMs,
                    $"{intent.Kind} {symbol} qty={intent.Quantity:F2}，{note}");
            }
            foreach (var record in records)
            {
                _executionPositions[record.Symbol] = ExecutionPosition(record.Symbol)
                    + (record.Status is "Submitted" or "Pending"
                        ? (record.IsBuy ? record.Quantity : -record.Quantity)
                        : 0);
            }
        }
    }

    private void AddIntentRecord(ShadowIntentRecord record)
    {
        _intents.Add(record);
        if (_intents.Count > 5_000)
        {
            _intents.RemoveRange(0, _intents.Count - 5_000);
        }
    }

    public void AddLog(long timeMs, string message)
    {
        lock (_gate) AddLogLocked(timeMs, message);
    }

    private void AddLogLocked(long timeMs, string message)
    {
        var clock = DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("yyyy-MM-dd HH:mm:ss");
        _logs.Add($"{clock} {message}");
        if (_logs.Count > 2_000)
        {
            _logs.RemoveRange(0, _logs.Count - 2_000);
        }
    }

    public void Fail(string error)
    {
        LastError = error;
        Status = StrategySessionStatus.Faulted;
        AddLog(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "FAULT " + error);
    }
}
