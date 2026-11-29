using Avalonia.Threading;
using TqSdk.Catalog;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.Desktop;

/// <summary>策略工作台 UI 共享状态：选择、参数、周期和回测合约；由各面板共用。</summary>
internal sealed class StrategyWorkbenchState
{
    public static readonly (string Label, long DurationNs)[] Periods =
    [
        ("1 分钟", 60_000_000_000),
        ("3 分钟", 180_000_000_000),
        ("5 分钟", 300_000_000_000),
        ("15 分钟", 900_000_000_000),
        ("30 分钟", 1_800_000_000_000),
        ("1 小时", 3_600_000_000_000),
        ("1 天", 86_400_000_000_000),
    ];

    private readonly Dictionary<string, Dictionary<string, double>> _parameters =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _contracts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StrategyExecutionSettings> _execution =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, StrategyBacktestRange> _ranges =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _backtestCapital = new(StringComparer.Ordinal);
    private readonly Func<string, IReadOnlyList<InstrumentSearchResult>>? _search;
    private readonly Func<IReadOnlyList<StrategyTradingAccount>>? _accounts;
    private readonly Func<string?>? _defaultAccount;
    private readonly StrategyWorkbenchStore? _store;
    private bool _loading;
    private long _selectedPeriodNs = Periods[0].DurationNs;
    private int _backtestReplayMs = 20;

    public StrategyWorkbenchState(
        StrategyController controller,
        Func<string, IReadOnlyList<InstrumentSearchResult>>? search = null,
        Func<IReadOnlyList<StrategyTradingAccount>>? accounts = null,
        Func<string?>? defaultAccount = null,
        StrategyWorkbenchStore? store = null)
    {
        Controller = controller;
        _search = search;
        _accounts = accounts;
        _defaultAccount = defaultAccount;
        _store = store;
        LoadPreferences();
        Controller.Updated += () => Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    public StrategyController Controller { get; }
    public event Action? Changed;

    public void Notify() => Changed?.Invoke();
    public string? SelectedDescriptorId { get; private set; }
    public string? SelectedSessionId { get; private set; }

    public long SelectedPeriodNs
    {
        get => _selectedPeriodNs;
        set
        {
            if (value == _selectedPeriodNs) return;
            _selectedPeriodNs = value;
            SavePreferences();
        }
    }

    /// <summary>回测回放速度（毫秒/根）；0 表示不等待、尽快跑完。</summary>
    public int BacktestReplayMs
    {
        get => _backtestReplayMs;
        set
        {
            var next = Math.Clamp(value, 0, 2_000);
            if (next == _backtestReplayMs) return;
            _backtestReplayMs = next;
            SavePreferences();
        }
    }

    public int SelectedPeriodIndex
    {
        get
        {
            for (var index = 0; index < Periods.Length; index++)
            {
                if (Periods[index].DurationNs == SelectedPeriodNs) return index;
            }
            return 0;
        }
    }

    public StrategyDescriptor? SelectedDescriptor =>
        Controller.Descriptors.FirstOrDefault(
            item => string.Equals(item.Id, SelectedDescriptorId, StringComparison.Ordinal));

    public StrategySession? SelectedSession =>
        SelectedSessionId is null ? null : Controller.Find(SelectedSessionId);

    public void SelectDescriptor(string id)
    {
        SelectedDescriptorId = id;
        SelectedSessionId = Controller.Find(id)?.Descriptor.Id;
        SavePreferences();
        Changed?.Invoke();
    }

    public void SelectSession(string? id)
    {
        SelectedSessionId = id;
        if (id is not null) SelectedDescriptorId = id;
        SavePreferences();
        Changed?.Invoke();
    }

    public IReadOnlyList<StrategyTradingAccount> Accounts =>
        _accounts?.Invoke() ?? [];

    public string DefaultAccountId =>
        _defaultAccount?.Invoke() ?? Accounts.FirstOrDefault()?.Id ?? "";

    public StrategyExecutionSettings ExecutionFor(StrategyDescriptor descriptor)
    {
        if (_execution.TryGetValue(descriptor.Id, out var value))
        {
            return string.IsNullOrWhiteSpace(value.AccountId)
                ? value with { AccountId = DefaultAccountId }
                : value;
        }
        value = new StrategyExecutionSettings
        {
            Mode = StrategyExecutionMode.Shadow,
            AccountId = DefaultAccountId,
        };
        _execution[descriptor.Id] = value;
        return value;
    }

    public double BacktestInitialCapitalFor(StrategyDescriptor descriptor) =>
        _backtestCapital.TryGetValue(descriptor.Id, out var value) && value > 0
            ? value
            : 10_000_000;

    public void SetBacktestInitialCapital(string strategyId, double value)
    {
        if (double.IsFinite(value) && value > 0)
        {
            _backtestCapital[strategyId] = Math.Clamp(value, 1_000, 10_000_000_000);
            SavePreferences();
        }
    }

    public StrategyBacktestRange BacktestRangeFor(StrategyDescriptor descriptor)
    {
        if (_ranges.TryGetValue(descriptor.Id, out var range)) return range;
        return new StrategyBacktestRange(null, null);
    }

    public void SetBacktestRange(string strategyId, long? startMs, long? endMs)
    {
        if (startMs is not null && endMs is not null && startMs > endMs)
        {
            (startMs, endMs) = (endMs, startMs);
        }
        _ranges[strategyId] = new StrategyBacktestRange(startMs, endMs);
        SavePreferences();
    }

    public void SetExecution(string strategyId, StrategyExecutionSettings settings)
    {
        _execution[strategyId] = settings;
        SavePreferences();
        Changed?.Invoke();
    }

    public string ContractFor(StrategyDescriptor descriptor)
    {
        if (_contracts.TryGetValue(descriptor.Id, out var value)
            && !string.IsNullOrWhiteSpace(value))
        {
            return value;
        }
        return descriptor.Symbols.FirstOrDefault() ?? "";
    }

    public void SetContract(string strategyId, string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return;
        _contracts[strategyId] = symbol.Trim();
        SavePreferences();
        Changed?.Invoke();
    }

    /// <summary>当前合约、主连/指数和同品种实际合约的候选列表。</summary>
    public IReadOnlyList<string> ContractSuggestions(StrategyDescriptor descriptor)
    {
        var values = new List<string>();
        var current = ContractFor(descriptor);
        if (!string.IsNullOrWhiteSpace(current)) values.Add(current);
        foreach (var symbol in descriptor.Symbols)
        {
            if (!string.IsNullOrWhiteSpace(symbol)) values.Add(symbol);
        }
        var product = ProductCode(current);
        if (!string.IsNullOrWhiteSpace(product))
        {
            values.Add($"KQ.m@{product}");
            values.Add($"KQ.i@{product}");
            if (_search is not null)
            {
                foreach (var result in _search(product).Take(40))
                {
                    values.Add(result.Instrument.InstrumentId);
                }
            }
        }
        return values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string ProductCode(string symbol)
    {
        var value = symbol.Trim();
        foreach (var prefix in new[] { "KQ.m@", "KQ.i@" })
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[prefix.Length..];
                break;
            }
        }
        var dot = value.IndexOf('.');
        if (dot < 0) return value;
        var exchange = value[..dot];
        var product = value[(dot + 1)..].TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return string.IsNullOrWhiteSpace(product) ? value : exchange + "." + product;
    }

    public Dictionary<string, double> ParametersFor(StrategyDescriptor descriptor)
    {
        if (_parameters.TryGetValue(descriptor.Id, out var values)) return values;
        values = descriptor.Parameters.ToDictionary(
            parameter => parameter.Id,
            parameter => parameter.Default,
            StringComparer.Ordinal);
        _parameters[descriptor.Id] = values;
        return values;
    }

    public void SetParameter(string strategyId, string parameterId, double value)
    {
        if (!_parameters.TryGetValue(strategyId, out var values))
        {
            var descriptor = Controller.Descriptors.FirstOrDefault(
                item => string.Equals(item.Id, strategyId, StringComparison.Ordinal));
            if (descriptor is null) return;
            values = ParametersFor(descriptor);
        }
        values[parameterId] = value;
        SavePreferences();
    }
    private void LoadPreferences()
    {
        if (_store is null) return;
        var loaded = _store.Load();
        _loading = true;
        try
        {
            SelectedDescriptorId = loaded.SelectedDescriptorId;
            if (loaded.SelectedPeriodNs > 0) _selectedPeriodNs = loaded.SelectedPeriodNs;
            _backtestReplayMs = Math.Clamp(loaded.BacktestReplayMs, 0, 2_000);
            foreach (var item in loaded.Strategies)
            {
                if (string.IsNullOrWhiteSpace(item.StrategyId)) continue;
                if (!string.IsNullOrWhiteSpace(item.Contract))
                {
                    _contracts[item.StrategyId] = item.Contract.Trim();
                }
                if (item.Parameters.Count > 0)
                {
                    _parameters[item.StrategyId] = new Dictionary<string, double>(
                        item.Parameters,
                        StringComparer.Ordinal);
                }
                if (item.Execution is not null) _execution[item.StrategyId] = item.Execution;
                _ranges[item.StrategyId] = new StrategyBacktestRange(
                    item.BacktestStartMs,
                    item.BacktestEndMs);
                if (item.BacktestInitialCapital > 0)
                {
                    _backtestCapital[item.StrategyId] = item.BacktestInitialCapital;
                }
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void SavePreferences()
    {
        if (_store is null || _loading) return;
        var ids = _contracts.Keys
            .Concat(_parameters.Keys)
            .Concat(_execution.Keys)
            .Concat(_ranges.Keys)
            .Concat(_backtestCapital.Keys)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var preferences = new StrategyWorkbenchPreferences
        {
            SelectedDescriptorId = SelectedDescriptorId,
            SelectedPeriodNs = _selectedPeriodNs,
            BacktestReplayMs = _backtestReplayMs,
            Strategies = ids.Select(id =>
            {
                var range = _ranges.GetValueOrDefault(id, new StrategyBacktestRange(null, null));
                return new StrategyPreference
                {
                    StrategyId = id,
                    Contract = _contracts.GetValueOrDefault(id),
                    Parameters = _parameters.TryGetValue(id, out var parameters)
                        ? new Dictionary<string, double>(parameters, StringComparer.Ordinal)
                        : new Dictionary<string, double>(StringComparer.Ordinal),
                    Execution = _execution.GetValueOrDefault(id),
                    BacktestStartMs = range.StartMs,
                    BacktestEndMs = range.EndMs,
                    BacktestInitialCapital = _backtestCapital.GetValueOrDefault(id, 10_000_000),
                };
            }).ToList(),
        };
        _store.Save(preferences);
    }
}

internal sealed record StrategyBacktestRange(long? StartMs, long? EndMs);

internal sealed record StrategyTradingAccount(string Id, string Label, string Type)
{
    public override string ToString() => $"{Label}（{Type}）";
}
