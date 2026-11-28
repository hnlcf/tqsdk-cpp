using Avalonia.Threading;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.Desktop;

/// <summary>策略工作台 UI 共享状态：选择、参数、周期；由列表/图表/监控面板共用。</summary>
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

    public StrategyWorkbenchState(StrategyController controller)
    {
        Controller = controller;
        Controller.Updated += () => Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    public StrategyController Controller { get; }
    public event Action? Changed;

    public void Notify() => Changed?.Invoke();
    public string? SelectedDescriptorId { get; private set; }
    public string? SelectedSessionId { get; private set; }
    public long SelectedPeriodNs { get; set; } = Periods[0].DurationNs;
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
        Changed?.Invoke();
    }

    public void SelectSession(string? id)
    {
        SelectedSessionId = id;
        if (id is not null) SelectedDescriptorId = id;
        Changed?.Invoke();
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
    }
}
