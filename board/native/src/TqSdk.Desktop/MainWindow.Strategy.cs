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
        var journalPath = Environment.GetEnvironmentVariable("TQSDK_STRATEGY_EXECUTION_PATH")
                          ?? Path.Combine(
                              Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                              "tqsdk",
                              "board",
                              "strategy-execution.json");
        var controller = new StrategyController(
            LoadStrategyBarsAsync,
            LookupStrategyMultiplier,
            settings => _trading is null
                ? null
                : new NodeStrategyOrderSink(_trading, _catalog),
            new StrategyExecutionJournal(journalPath),
            LookupStrategyPriceSpec);
        _strategyState = new StrategyWorkbenchState(
            controller,
            query => SearchSymbols(query, 40),
            () => _accounts?.Accounts.Select(item => item.AccountId).ToArray() ?? [],
            () => _account ?? _accounts?.Default);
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
            var modeText = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY_MODE");
            var mode = Enum.TryParse<StrategyExecutionMode>(modeText, ignoreCase: true, out var parsedMode)
                ? parsedMode
                : StrategyExecutionMode.Shadow;
            var accountOverride = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY_ACCOUNT");
            var execution = StrategyState.ExecutionFor(descriptor) with
            {
                Mode = mode,
                AccountId = string.IsNullOrWhiteSpace(accountOverride)
                    ? StrategyState.DefaultAccountId
                    : accountOverride.Trim(),
                MaxPosition = 1,
                AllowShort = false,
                PriceOffsetTicks = 1,
            };
            if (mode != StrategyExecutionMode.Shadow
                && string.IsNullOrWhiteSpace(execution.AccountId))
            {
                throw new InvalidOperationException("非影子自检必须提供执行账户");
            }
            if (mode != StrategyExecutionMode.Shadow)
            {
                StrategyState.SetExecution(descriptor.Id, execution);
            }
            var parameters = new Dictionary<string, double>
            {
                ["fast"] = 2,
                ["slow"] = 3,
            };
            await controller.StartAsync(
                descriptor,
                parameters,
                60_000_000_000,
                string.IsNullOrWhiteSpace(symbolOverride) ? null : symbolOverride,
                execution);
            var session = await WaitForWarmupAsync(
                controller, descriptor.Id, symbol, TimeSpan.FromSeconds(25));
            var injected = 0;
            var cancelRequested = false;
            var cancelVerified = false;
            var firstRun = Array.Empty<StrategyExecutionRecord>();
            var restartRun = Array.Empty<StrategyExecutionRecord>();
            if (session is not null
                && mode != StrategyExecutionMode.Shadow
                && Flag("TQSDK_SELFTEST_STRATEGY_INJECT"))
            {
                var bars = BuildDiagnosticBars(session, symbol);
                await controller.InjectBarsForDiagnosticsAsync(descriptor.Id, symbol, bars);
                injected = bars.Count;
                firstRun = await WaitForExecutionRecordsAsync(session, TimeSpan.FromSeconds(15));
                if (Flag("TQSDK_SELFTEST_STRATEGY_CANCEL") && session.OrderSink is not null)
                {
                    cancelRequested = true;
                    await session.OrderSink.CancelAllAsync(execution.AccountId!, symbol);
                    cancelVerified = await WaitForNoActiveOrdersAsync(
                        execution.AccountId!,
                        symbol,
                        TimeSpan.FromSeconds(10));
                }
                if (Flag("TQSDK_SELFTEST_STRATEGY_RESTART"))
                {
                    await controller.StopAsync(descriptor.Id);
                    await Task.Delay(500);
                    await controller.StartAsync(
                        descriptor,
                        parameters,
                        60_000_000_000,
                        string.IsNullOrWhiteSpace(symbolOverride) ? null : symbolOverride,
                        execution);
                    var restarted = await WaitForWarmupAsync(
                        controller, descriptor.Id, symbol, TimeSpan.FromSeconds(25));
                    if (restarted is not null)
                    {
                        await controller.InjectBarsForDiagnosticsAsync(descriptor.Id, symbol, bars);
                        restartRun = await WaitForExecutionRecordsAsync(
                            restarted, TimeSpan.FromSeconds(15));
                        session = restarted;
                    }
                }
            }
            if (session is not null && !Flag("TQSDK_SELFTEST_KEEP_RUNNING"))
            {
                await controller.StopAsync(descriptor.Id);
            }
            var duplicates = restartRun.Count(record => record.Status == "Duplicate");
            var executed = firstRun.Any(record => record.Status is "Submitted" or "Duplicate")
                           || restartRun.Any(record => record.Status is "Submitted" or "Duplicate");
            WriteSelftest("strategy", new
            {
                ok = session is not null
                     && session.Bars(symbol).Count >= 30
                     && session.IsWarmedUp
                     && (injected == 0 || executed)
                     && (!Flag("TQSDK_SELFTEST_STRATEGY_RESTART") || duplicates > 0)
                     && (!cancelRequested || cancelVerified),
                descriptors = string.Join(",", descriptors.Select(item => item.Id)),
                status = session?.Status.ToString(),
                symbol,
                mode = execution.Mode.ToString(),
                account = execution.AccountId,
                bars = session?.Bars(symbol).Count ?? 0,
                intents = session?.Intents.Count ?? 0,
                fills = session?.Account.Fills.Count ?? 0,
                equity = session?.Account.Equity ?? 0,
                injected,
                firstRun = firstRun.Select(DescribeExecution).ToArray(),
                restartRun = restartRun.Select(DescribeExecution).ToArray(),
                restartDuplicates = duplicates,
                cancelRequested,
                cancelVerified,
                logs = session is null ? [] : session.Logs.TakeLast(8).ToArray(),
            });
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

    private static async Task<StrategySession?> WaitForWarmupAsync(
        StrategyController controller,
        string strategyId,
        string symbol,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var session = controller.Find(strategyId);
            if (session is { IsWarmedUp: true } && session.Bars(symbol).Count >= 30)
            {
                return session;
            }
            if (session is { Status: StrategySessionStatus.Faulted }) return session;
            await Task.Delay(200);
        }
        return controller.Find(strategyId);
    }

    private static async Task<StrategyExecutionRecord[]> WaitForExecutionRecordsAsync(
        StrategySession session,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var records = session.ExecutionRecords.ToArray();
            if (records.Any(record => record.Status is "Submitted" or "Failed" or "Duplicate"))
            {
                await Task.Delay(200);
                return session.ExecutionRecords.ToArray();
            }
            await Task.Delay(100);
        }
        return session.ExecutionRecords.ToArray();
    }

    /// <summary>生成确定性的先跌后涨 bar 序列，用于驱动均线交叉并覆盖报单路径。</summary>
    private static IReadOnlyList<StrategyBar> BuildDiagnosticBars(
        StrategySession session,
        string symbol)
    {
        var last = session.Bars(symbol).LastOrDefault()
                   ?? throw new InvalidOperationException("策略没有历史 bar，无法注入诊断 bar");
        var baseTime = Math.Max(
            last.TimeMs,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + 86_400_000;
        baseTime -= baseTime % 60_000;
        var bars = new List<StrategyBar>();
        var previous = last.Close;
        for (var index = 0; index < 10; index++)
        {
            var factor = index < 5
                ? 0.99 - index * 0.01
                : 1.02 + (index - 5) * 0.01;
            var close = Math.Round(last.Close * factor, 4);
            bars.Add(new StrategyBar(
                baseTime + index * 60_000,
                previous,
                Math.Max(previous, close),
                Math.Min(previous, close),
                close,
                10 + index));
            previous = close;
        }
        return bars;
    }

    /// <summary>撤单后轮询 node 订单，确认该合约已无活动委托；用于自检硬断言。</summary>
    private async Task<bool> WaitForNoActiveOrdersAsync(
        string accountId,
        string symbol,
        TimeSpan timeout)
    {
        if (_trading is null) return false;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var orders = await _trading.GetOrdersAsync(accountId);
            var active = orders.Values.Any(order =>
                string.Equals(order.InstrumentId, symbol, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(order.Status)
                && order.Status is not ("FINISHED" or "CANCELLED" or "REJECTED" or "ALLTRADED"
                    or "已撤" or "全部成交" or "已拒绝"));
            if (!active) return true;
            await Task.Delay(200);
        }
        return false;
    }

    private static object DescribeExecution(StrategyExecutionRecord record) => new
    {
        record.TimeMs,
        record.Side,
        record.Offset,
        record.Quantity,
        record.LimitPrice,
        record.Status,
        record.OrderId,
        record.Error,
        record.Reason,
    };

    private static bool Flag(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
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

    private (double PriceTick, int PriceDecimals) LookupStrategyPriceSpec(string symbol)
    {
        var instrument = _catalog?.Find(symbol);
        var tick = instrument?.PriceTick is > 0 ? instrument.PriceTick.Value : 0.01;
        var decimals = instrument?.PriceDecs is >= 0 ? instrument.PriceDecs.Value : 2;
        return (tick, decimals);
    }
}
