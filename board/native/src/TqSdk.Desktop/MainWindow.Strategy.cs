using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TqSdk.Accounts;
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
            LookupStrategyPriceSpec,
            LoadStrategyBarsRangeAsync);
        _strategyState = new StrategyWorkbenchState(
            controller,
            query => SearchSymbols(query, 40),
            () =>
            {
                var vault = _accountWorkspace?.LoadAccounts()
                    .Where(account => account.Enabled)
                    .Select(account => new StrategyTradingAccount(
                        account.Id,
                        string.IsNullOrWhiteSpace(account.Label) ? account.Id : account.Label,
                        account.Type == AccountType.Ctp ? "CTP 直连" : "TQ TD"))
                    .ToArray() ?? [];
                if (vault.Length > 0) return vault;
                return _accounts?.Accounts
                    .Select(item => new StrategyTradingAccount(
                        item.AccountId,
                        string.IsNullOrWhiteSpace(item.Label) ? item.AccountId : item.Label,
                        "节点账户"))
                    .ToArray() ?? [];
            },
            () => _account ?? _accounts?.Default,
            new StrategyWorkbenchStore());
        return _strategyState;
    }

    private async void OnPluginManagerClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await PluginManagerWindow.ShowAsync(this);
            await StrategyState.Controller.ReloadHostAsync();
            StrategyState.Notify();
        }
        catch (Exception exception)
        {
            StatusText.Text = "插件管理失败: " + exception.Message;
            AppLog.Warn("Plugins", "plugin manager failed", exception);
        }
    }

    private async void OnStrategyPageClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await InitializeWorkspaceTabsAsync();
            if (_workspaceTabs.Values.FirstOrDefault(
                    tab => string.Equals(tab.Tag as string, "strategy-workbench", StringComparison.Ordinal))
                is { } strategyTab)
            {
                MainTabs.SelectedItem = strategyTab;
                return;
            }
            await _workspaceStore.LoadAsync();
            var page = await _workspaceStore.EnsurePageAsync(
                "strategy-workbench",
                "策略",
                InitialLayouts.StrategyPage().ToJson());
            AddWorkspaceTab(page, select: true);
        }
        catch (Exception exception)
        {
            StatusText.Text = "打开策略页面失败: " + exception.Message;
            AppLog.Warn("Strategy", "open strategy page failed", exception);
        }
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

    /// <summary>
    /// 回测专用 K 线加载：从 end 向 start 逐页回溯，最多加载
    /// TQSDK_BACKTEST_MAX_BARS（默认 50,000）根，避免一次拉整段分钟线拖垮 UI。
    /// start/end 为 null 时分别表示最早可用/最新数据。
    /// </summary>
    private async Task<StrategyBacktestHistoryResult> LoadStrategyBarsRangeAsync(
        string symbol,
        long durationNs,
        long? startMs,
        long? endMs,
        CancellationToken cancellationToken)
    {
        var marketData = _marketData;
        if (marketData is null) return new StrategyBacktestHistoryResult([], false);
        var maxBars = int.TryParse(
            Environment.GetEnvironmentVariable("TQSDK_BACKTEST_MAX_BARS"),
            out var parsedMax)
            ? Math.Clamp(parsedMax, 100, 200_000)
            : 50_000;
        return await StrategyBacktestHistory.LoadWithResultAsync(
            symbol,
            durationNs,
            startMs,
            endMs,
            maxBars,
            async (target, duration, limit, beforeNs, token) =>
            {
                var result = await marketData.GetKlineAsync(
                    target,
                    duration,
                    limit,
                    before: beforeNs,
                    cancellationToken: token).ConfigureAwait(false);
                return result.Bars;
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task RunStrategyBacktestSelftestAsync()
    {
        try
        {
            var controller = StrategyState.Controller;
            var descriptors = await controller.RefreshAsync();
            var descriptor = descriptors.FirstOrDefault(item => item.Id == "builtin.sma-cross")
                             ?? descriptors.FirstOrDefault()
                             ?? throw new InvalidOperationException("no strategy descriptors");
            var symbol = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY_SYMBOL");
            if (string.IsNullOrWhiteSpace(symbol)) symbol = descriptor.Symbols.FirstOrDefault() ?? "SHFE.rb2701";
            StrategyState.SetContract(descriptor.Id, symbol);
            var periodNs = long.TryParse(
                Environment.GetEnvironmentVariable("TQSDK_SELFTEST_BACKTEST_PERIOD_NS"),
                out var parsedPeriod)
                ? Math.Clamp(parsedPeriod, 1_000_000_000, 30L * 24 * 3600 * 1_000_000_000)
                : 60_000_000_000;
            StrategyState.SelectedPeriodNs = periodNs;
            long? ReadTime(string name)
            {
                var text = Environment.GetEnvironmentVariable(name);
                return DateTimeOffset.TryParse(text, out var parsed)
                    ? parsed.ToUnixTimeMilliseconds()
                    : null;
            }
            var start = ReadTime("TQSDK_SELFTEST_BACKTEST_START");
            var end = ReadTime("TQSDK_SELFTEST_BACKTEST_END");
            var replayMs = int.TryParse(
                Environment.GetEnvironmentVariable("TQSDK_SELFTEST_BACKTEST_REPLAY_MS"),
                out var parsedReplay)
                ? Math.Clamp(parsedReplay, 0, 2_000)
                : 0;
            await controller.StartBacktestAsync(
                descriptor,
                new Dictionary<string, double> { ["fast"] = 2, ["slow"] = 3 },
                periodNs,
                symbol,
                start,
                end,
                StrategyState.BacktestInitialCapitalFor(descriptor),
                replayMs);
            StrategyState.SelectSession(descriptor.Id);
            var deadline = DateTime.UtcNow.AddSeconds(300);
            StrategySession? session = null;
            var samples = new List<object>();
            var lastProgress = -1.0;
            var started = DateTime.UtcNow;
            while (DateTime.UtcNow < deadline)
            {
                session = controller.Find(descriptor.Id);
                if (session is not null && session.BacktestProgress > lastProgress + 0.0001)
                {
                    lastProgress = session.BacktestProgress;
                    samples.Add(new
                    {
                        elapsedMs = (long)(DateTime.UtcNow - started).TotalMilliseconds,
                        progress = session.BacktestProgress,
                        fills = session.Account.Fills.Count,
                        logs = session.Logs.Count,
                        equity = session.Account.Equity,
                    });
                }
                if (session?.BacktestSummary is not null
                    || session?.Status is StrategySessionStatus.Stopped or StrategySessionStatus.Faulted)
                {
                    break;
                }
                await Task.Delay(200);
            }
            var firstSummary = session?.BacktestSummary;
            var repeat = Flag("TQSDK_SELFTEST_BACKTEST_REPEAT");
            var monitor = this.GetVisualDescendants()
                              .OfType<StrategyMonitorWidget>()
                              .FirstOrDefault(widget => widget.IsEffectivelyVisible)
                          ?? this.GetVisualDescendants()
                              .OfType<StrategyMonitorWidget>()
                              .FirstOrDefault();
            BacktestSummary? repeatedSummary = null;
            if (repeat)
            {
                await controller.StartBacktestAsync(
                    descriptor,
                    new Dictionary<string, double> { ["fast"] = 2, ["slow"] = 3 },
                    periodNs,
                    symbol,
                    start,
                    end,
                    StrategyState.BacktestInitialCapitalFor(descriptor),
                    replayMs);
                StrategyState.SelectSession(descriptor.Id);
                var repeatDeadline = DateTime.UtcNow.AddSeconds(300);
                while (DateTime.UtcNow < repeatDeadline)
                {
                    var candidate = controller.Find(descriptor.Id);
                    if (candidate?.BacktestSummary is { } candidateSummary
                        && !ReferenceEquals(candidateSummary, firstSummary)
                        && candidate.Status == StrategySessionStatus.Stopped)
                    {
                        session = candidate;
                        repeatedSummary = candidateSummary;
                        break;
                    }
                    await Task.Delay(200);
                }
                var selectDeadline = DateTime.UtcNow.AddSeconds(5);
                while (monitor is not null
                       && monitor.SelectedTabIndex != 5
                       && DateTime.UtcNow < selectDeadline)
                {
                    await Task.Delay(100);
                }
            }
            session ??= controller.Find(descriptor.Id);
            var summary = repeatedSummary ?? session?.BacktestSummary;
            var autoSelectedSummary = !repeat || monitor is { SelectedTabIndex: 5 };
            var minimumBars = start is not null || end is not null ? 10 : 600;
            var monitorTabs = monitor is null
                ? ""
                : await monitor.CaptureTabLayoutAsync();
            var monitorRowsOk = monitor is null || monitor.LastTabRowsOk;
            WriteSelftest("strategy-backtest", new
            {
                ok = session is not null
                     && summary is not null
                     && session.Status == StrategySessionStatus.Stopped
                     && summary.Bars >= minimumBars
                     && double.IsFinite(summary.TotalReturn)
                     && monitorRowsOk
                     && (!repeat || repeatedSummary is not null)
                     && autoSelectedSummary,
                symbol,
                bars = summary?.Bars,
                fills = session?.Account.Fills.Count ?? 0,
                initialEquity = summary?.InitialEquity,
                finalEquity = summary?.FinalEquity,
                start = summary is null ? null : StrategyDateTime(summary.StartTimeMs),
                end = summary is null ? null : StrategyDateTime(summary.EndTimeMs),
                totalReturn = summary?.TotalReturn,
                annualized = summary?.AnnualizedReturn,
                maxDrawdown = summary?.MaxDrawdown,
                sharpe = summary?.Sharpe,
                winRate = summary?.WinRate,
                profitFactor = summary?.ProfitFactor,
                status = session?.Status.ToString(),
                replayMs,
                samples,
                repeat,
                repeated = repeatedSummary is not null,
                autoSelectedSummary,
                monitorFound = monitor is not null,
                monitorTabs,
                error = session?.LastError,
            });
        }
        catch (Exception exception)
        {
            WriteSelftest("strategy-backtest", new { ok = false, error = exception.ToString() });
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
        {
            Dispatcher.UIThread.Post(Close);
        }
    }

    /// <summary>
    /// 回测边界 selftest：mode=stop 验证中途停止后不再喂 bar；
    /// mode=empty 验证无 K 线区间进入 Faulted 且日志包含原因。
    /// </summary>
    internal async Task RunStrategyBacktestEdgeSelftestAsync(string mode)
    {
        try
        {
            var controller = StrategyState.Controller;
            var descriptors = await controller.RefreshAsync();
            var descriptor = descriptors.FirstOrDefault(item => item.Id == "builtin.sma-cross")
                             ?? descriptors.FirstOrDefault()
                             ?? throw new InvalidOperationException("no strategy descriptors");
            var symbol = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_STRATEGY_SYMBOL");
            if (string.IsNullOrWhiteSpace(symbol)) symbol = descriptor.Symbols.FirstOrDefault() ?? "SHFE.rb2701";
            StrategyState.SetContract(descriptor.Id, symbol);
            var periodNs = long.TryParse(
                Environment.GetEnvironmentVariable("TQSDK_SELFTEST_BACKTEST_PERIOD_NS"),
                out var parsedPeriod)
                ? Math.Clamp(parsedPeriod, 1_000_000_000, 30L * 24 * 3600 * 1_000_000_000)
                : 86_400_000_000_000;
            StrategyState.SelectedPeriodNs = periodNs;
            long? ReadTime(string name)
            {
                var text = Environment.GetEnvironmentVariable(name);
                return DateTimeOffset.TryParse(text, out var parsed)
                    ? parsed.ToUnixTimeMilliseconds()
                    : null;
            }
            var start = ReadTime("TQSDK_SELFTEST_BACKTEST_START");
            var end = ReadTime("TQSDK_SELFTEST_BACKTEST_END");
            var replayMs = int.TryParse(
                Environment.GetEnvironmentVariable("TQSDK_SELFTEST_BACKTEST_REPLAY_MS"),
                out var parsedReplay)
                ? Math.Clamp(parsedReplay, 0, 2_000)
                : (mode == "stop" ? 20 : 0);
            var stopAfterMs = int.TryParse(
                Environment.GetEnvironmentVariable("TQSDK_SELFTEST_BACKTEST_STOP_AFTER_MS"),
                out var parsedStop)
                ? Math.Clamp(parsedStop, 0, 10_000)
                : 300;
            if (mode == "empty")
            {
                // 周末没有日线；若节点返回更早的交易日，start/end 过滤后仍为空，
                // 能稳定覆盖“区间无 K 线”而不是历史服务超时。
                var emptyStart = new DateTimeOffset(
                    2026, 11, 21, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
                start = emptyStart;
                end = emptyStart + 2 * 86_400_000L - 1;
            }
            if (mode == "limit")
            {
                Environment.SetEnvironmentVariable("TQSDK_BACKTEST_MAX_BARS", "100");
            }
            await controller.StartBacktestAsync(
                descriptor,
                new Dictionary<string, double> { ["fast"] = 2, ["slow"] = 3 },
                periodNs,
                symbol,
                start,
                end,
                StrategyState.BacktestInitialCapitalFor(descriptor),
                replayMs);
            StrategyState.SelectSession(descriptor.Id);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            StrategySession? session = null;
            var barsAtStop = 0;
            var progressAtStop = 0.0;
            var barsStable = false;
            var stopLogged = false;
            var limitLogged = false;
            var ok = false;
            if (mode == "stop")
            {
                while (DateTime.UtcNow < deadline)
                {
                    session = controller.Find(descriptor.Id);
                    if (session is { IsRunning: true } && session.BacktestProgress > 0) break;
                    if (session?.Status is StrategySessionStatus.Faulted or StrategySessionStatus.Stopped)
                    {
                        break;
                    }
                    await Task.Delay(20);
                }
                if (stopAfterMs > 0) await Task.Delay(stopAfterMs);
                session = controller.Find(descriptor.Id);
                if (session is not null)
                {
                    await controller.StopAsync(descriptor.Id);
                    barsAtStop = session.Bars(symbol).Count;
                    progressAtStop = session.BacktestProgress;
                    var settleDeadline = DateTime.UtcNow.AddSeconds(5);
                    while (session.IsRunning && DateTime.UtcNow < settleDeadline)
                    {
                        await Task.Delay(20);
                    }
                    await Task.Delay(500);
                    barsStable = session.Bars(symbol).Count == barsAtStop;
                    stopLogged = session.Logs.Any(
                        line => line.Contains("策略已停止", StringComparison.Ordinal));
                }
                session = controller.Find(descriptor.Id);
                ok = session is not null
                     && session.Status == StrategySessionStatus.Stopped
                     && session.BacktestSummary is null
                     && barsAtStop > 0
                     && progressAtStop is > 0 and < 1
                     && barsStable
                     && stopLogged;
            }
            else if (mode == "empty")
            {
                while (DateTime.UtcNow < deadline)
                {
                    session = controller.Find(descriptor.Id);
                    if (session?.Status is StrategySessionStatus.Faulted or StrategySessionStatus.Stopped)
                    {
                        break;
                    }
                    await Task.Delay(50);
                }
                session = controller.Find(descriptor.Id);
                var error = session?.LastError ?? "";
                ok = session is not null
                     && session.Status == StrategySessionStatus.Faulted
                     && session.BacktestSummary is null
                     && error.Contains("没有 K 线", StringComparison.Ordinal)
                     && session.Logs.Any(line => line.Contains("FAULT", StringComparison.Ordinal));
            }
            else if (mode == "limit")
            {
                while (DateTime.UtcNow < deadline)
                {
                    session = controller.Find(descriptor.Id);
                    if (session?.BacktestSummary is not null
                        || session?.Status is StrategySessionStatus.Stopped or StrategySessionStatus.Faulted)
                    {
                        break;
                    }
                    await Task.Delay(50);
                }
                session = controller.Find(descriptor.Id);
                limitLogged = session?.Logs.Any(
                    line => line.Contains("根上限", StringComparison.Ordinal)) ?? false;
                ok = session is not null
                     && session.Status == StrategySessionStatus.Stopped
                     && session.BacktestSummary is { Bars: 100 }
                     && limitLogged;
            }
            else
            {
                throw new InvalidOperationException($"unknown backtest edge mode: {mode}");
            }
            WriteSelftest("strategy-backtest-edge", new
            {
                ok,
                mode,
                symbol,
                status = session?.Status.ToString(),
                barsAtStop,
                progressAtStop,
                barsStable,
                stopLogged,
                limitLogged,
                hasSummary = session?.BacktestSummary is not null,
                bars = session?.BacktestSummary?.Bars,
                lastError = session?.LastError,
                logs = session is null
                    ? Array.Empty<string>()
                    : session.Logs.TakeLast(8).ToArray(),
            });
        }
        catch (Exception exception)
        {
            WriteSelftest("strategy-backtest-edge", new
            {
                ok = false,
                mode,
                error = exception.ToString(),
            });
        }
        if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
        {
            Dispatcher.UIThread.Post(Close);
        }
    }

    private static string StrategyDateTime(long timeMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("yyyy-MM-dd HH:mm");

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
