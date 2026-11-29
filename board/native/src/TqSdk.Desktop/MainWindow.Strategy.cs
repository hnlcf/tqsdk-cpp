using Avalonia.Threading;
using TqSdk.Contracts;
using TqSdk.MarketData;
using TqSdk.Host.Contracts;
using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;

namespace TqSdk.Desktop;

/// <summary>主窗口的策略工作台装配：共享 controller/state，给工作区上下文使用。</summary>
public partial class MainWindow
{
    private StrategyWorkbenchState? _strategyState;

    private StrategyWorkbenchState StrategyState =>
        _strategyState ??= CreateStrategyState();

    private StrategyWorkbenchState CreateStrategyState()
    {
        var controller = new StrategyController(
            LoadStrategyBarsAsync,
            LookupStrategyMultiplier);
        _strategyState = new StrategyWorkbenchState(
            controller,
            query => SearchSymbols(query, 40));
        return _strategyState;
    }

    private async Task<IReadOnlyList<StrategyBar>> LoadStrategyBarsAsync(
        string symbol,
        long durationNs,
        CancellationToken cancellationToken)
    {
        if (_marketData is null) return [];
        var result = await _marketData.GetKlineAsync(
            symbol,
            durationNs,
            500,
            cancellationToken: cancellationToken);
        return result.Bars
            .Select(bar => new StrategyBar(
                TqTime.ToMilliseconds(bar.DateTime),
                bar.Open,
                bar.High,
                bar.Low,
                bar.Close,
                bar.Volume))
            .ToArray();
    }

    internal async Task RunStrategySelftestAsync()
    {
        try
        {
            var controller = StrategyState.Controller;
            var descriptors = await controller.RefreshAsync();
            var descriptor = descriptors.FirstOrDefault(item => item.Id == "builtin.sma-cross")
                             ?? descriptors.FirstOrDefault()
                             ?? throw new InvalidOperationException("no strategy descriptors");
            var symbolOverride = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY_SYMBOL");
            var symbol = string.IsNullOrWhiteSpace(symbolOverride)
                ? descriptor.Symbols.FirstOrDefault() ?? "SHFE.rb2701"
                : symbolOverride.Trim();
            StrategyState.SetContract(descriptor.Id, symbol);
            StrategyState.SelectedPeriodNs = 60_000_000_000;
            await controller.StartAsync(
                descriptor,
                new Dictionary<string, double>
                {
                    ["fast"] = 2,
                    ["slow"] = 3,
                },
                60_000_000_000,
                string.IsNullOrWhiteSpace(symbolOverride) ? null : symbolOverride);
            var deadline = DateTime.UtcNow.AddSeconds(25);
            StrategySession? session = null;
            while (DateTime.UtcNow < deadline)
            {
                session = controller.Find(descriptor.Id);
                if (session is { IsWarmedUp: true } current && current.Bars(symbol).Count >= 30) break;
                await Task.Delay(250);
            }
            session = controller.Find(descriptor.Id);
            WriteSelftest("strategy", new
            {
                ok = session is not null
                     && session.Bars(symbol).Count >= 30
                     && session.IsWarmedUp,
                descriptors = string.Join(",", descriptors.Select(item => item.Id)),
                status = session?.Status.ToString(),
                symbol,
                bars = session?.Bars(symbol).Count ?? 0,
                intents = session?.Intents.Count ?? 0,
                fills = session?.Account.Fills.Count ?? 0,
                equity = session?.Account.Equity ?? 0,
                logs = session is null ? [] : session.Logs.TakeLast(5).ToArray(),
            });
            if (session is not null
                && Environment.GetEnvironmentVariable("TQSDK_SELFTEST_KEEP_RUNNING") != "1")
            {
                await controller.StopAsync(descriptor.Id);
            }
        }
        catch (Exception exception)
        {
            WriteSelftest("strategy", new { ok = false, error = exception.ToString() });
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
        {
            Dispatcher.UIThread.Post(Close);
        }
    }

    internal Task RunPluginManagerSelftestAsync()
    {
        try
        {
            var service = new PluginManagerService();
            var indicators = service.Scan(PluginKind.Indicator);
            var strategies = service.Scan(PluginKind.Strategy);
            WriteSelftest("plugins", new
            {
                ok = true,
                indicatorDirectory = PluginManagerService.IndicatorDirectory,
                strategyDirectory = PluginManagerService.StrategyDirectory,
                indicators = indicators.Count,
                strategies = strategies.Count,
                indicatorAllowed = indicators.Count(item => item.Allowed),
                strategyAllowed = strategies.Count(item => item.Allowed),
                ids = strategies.Select(item => item.PluginId ?? item.FileName).ToArray(),
                trustPath = PluginTrustPolicy.DefaultPath,
            });
        }
        catch (Exception exception)
        {
            WriteSelftest("plugins", new { ok = false, error = exception.ToString() });
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
        {
            Dispatcher.UIThread.Post(Close);
        }
        return Task.CompletedTask;
    }

    private double LookupStrategyMultiplier(string symbol)
    {
        var value = _catalog?.Find(symbol)?.VolumeMultiple;
        return value is > 0 ? value.Value : 1.0;
    }
}
