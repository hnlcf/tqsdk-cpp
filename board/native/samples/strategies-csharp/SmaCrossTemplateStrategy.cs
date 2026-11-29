using TqSdk.Strategy.Contracts;

namespace TqSdk.Sample.CSharpStrategy;

/// <summary>
/// 策略插件模板（同时是可运行的 SMA 交叉示例）。
/// 复制本文件后修改 Descriptor.Id / 名称 / 参数 / 合约和 OnEvent 逻辑。
/// 策略只能返回意图；下单、风控、审计由客户端负责。
/// </summary>
public sealed class SmaCrossTemplateStrategy : IStrategyPlugin
{
    private readonly List<double> _closes = [];
    private int _fast = 5;
    private int _slow = 20;
    private double? _previousFast;
    private double? _previousSlow;

    public StrategyDescriptor Descriptor { get; } = new(
        "user.csharp-sma-cross",
        "C# SMA 交叉示例",
        "1.0.0",
        StrategyApi.Version,
        [
            new StrategyParameterDescriptor("fast", "快线", 5, 2, 200, 1),
            new StrategyParameterDescriptor("slow", "慢线", 20, 3, 500, 1),
        ],
        ["SHFE.rb2701"])
    {
        Plots =
        [
            new StrategyPlotDescriptor("fast", "快线 MA", StrategyPlotPane.Main, "#f0b90b"),
            new StrategyPlotDescriptor("slow", "慢线 MA", StrategyPlotPane.Main, "#53b7ff"),
        ],
    };

    public void Start(IReadOnlyDictionary<string, double> parameters)
    {
        _fast = Normalize(parameters, "fast", 5);
        _slow = Normalize(parameters, "slow", 20);
        if (_fast >= _slow) (_fast, _slow) = (_slow, _fast);
        _closes.Clear();
        _previousFast = null;
        _previousSlow = null;
    }

    public StrategyDecision OnEvent(StrategyEvent value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.Kind != StrategyEventKind.Bar || value.Bar is not { } bar)
        {
            return new StrategyDecision([]);
        }
        _closes.Add(bar.Close);
        if (_closes.Count < _slow)
        {
            return new StrategyDecision([]);
        }
        var fast = _closes.Skip(_closes.Count - _fast).Average();
        var slow = _closes.Skip(_closes.Count - _slow).Average();
        var plots = new[]
        {
            new StrategyPlotSample("fast", fast),
            new StrategyPlotSample("slow", slow),
        };
        StrategyIntent? intent = null;
        if (_previousFast is { } previousFast && _previousSlow is { } previousSlow)
        {
            if (previousFast <= previousSlow && fast > slow && value.State.Position <= 0)
            {
                intent = new StrategyIntent(
                    StrategyIntentKind.TargetPosition,
                    value.Symbol,
                    1,
                    "fast crossed above slow");
            }
            else if (previousFast >= previousSlow && fast < slow && value.State.Position >= 0)
            {
                intent = new StrategyIntent(
                    StrategyIntentKind.TargetPosition,
                    value.Symbol,
                    -1,
                    "fast crossed below slow");
            }
        }
        _previousFast = fast;
        _previousSlow = slow;
        return new StrategyDecision(intent is null ? [] : [intent])
        {
            Plots = plots,
        };
    }

    public void Stop()
    {
        _closes.Clear();
        _previousFast = null;
        _previousSlow = null;
    }

    private static int Normalize(
        IReadOnlyDictionary<string, double> parameters,
        string id,
        int fallback) =>
        (int)Math.Clamp(
            parameters.TryGetValue(id, out var value) ? Math.Round(value) : fallback,
            1,
            500);
}
