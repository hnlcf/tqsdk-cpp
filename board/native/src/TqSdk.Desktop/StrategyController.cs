using TqSdk.Strategy.Contracts;
using TqSdk.Strategy.Trading;
using TqSdk.StrategyHost.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 策略工作台的客户端运行时：独立 StrategyHost + 影子账户 + bar 轮询。
/// 这一版不向 node 下单；意图只在本地模拟成交并生成权益曲线。
/// </summary>
internal sealed class StrategyController : IAsyncDisposable
{
    private readonly Func<string, long, CancellationToken, Task<IReadOnlyList<StrategyBar>>> _loadBars;
    private readonly Func<string, double> _multiplier;
    private readonly Func<StrategyExecutionSettings, IStrategyOrderSink?>? _sinkFactory;
    private readonly Func<string, (double PriceTick, int PriceDecimals)> _instrumentSpec;
    private readonly StrategyExecutionEngine _executionEngine;
    private readonly SemaphoreSlim _hostGate = new(1, 1);
    private readonly SemaphoreSlim _eventGate = new(1, 1);
    private readonly Dictionary<string, StrategySession> _sessions = new(StringComparer.Ordinal);
    private readonly object _sessionGate = new();
    private StrategyHostProcess? _host;
    private StrategyHostClient? _client;
    private IReadOnlyList<StrategyDescriptor> _descriptors = [];
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private bool _disposed;

    public StrategyController(
        Func<string, long, CancellationToken, Task<IReadOnlyList<StrategyBar>>> loadBars,
        Func<string, double> multiplier,
        Func<StrategyExecutionSettings, IStrategyOrderSink?>? sinkFactory = null,
        StrategyExecutionJournal? executionJournal = null,
        Func<string, (double PriceTick, int PriceDecimals)>? instrumentSpec = null)
    {
        _loadBars = loadBars;
        _multiplier = multiplier;
        _sinkFactory = sinkFactory;
        _instrumentSpec = instrumentSpec ?? (_ => (0.01, 2));
        _executionEngine = new StrategyExecutionEngine(
            executionJournal ?? new StrategyExecutionJournal());
    }

    public event Action? Updated;

    public IReadOnlyList<StrategyDescriptor> Descriptors => _descriptors;

    public IReadOnlyList<StrategySession> Sessions
    {
        get
        {
            lock (_sessionGate) return _sessions.Values.ToArray();
        }
    }

    public StrategySession? Find(string strategyId)
    {
        lock (_sessionGate) return _sessions.GetValueOrDefault(strategyId);
    }

    public async Task<IReadOnlyList<StrategyDescriptor>> RefreshAsync(
        CancellationToken cancellationToken = default)
    {
        var client = await EnsureHostAsync(cancellationToken).ConfigureAwait(false);
        _descriptors = await client.ListAsync(cancellationToken).ConfigureAwait(false);
        Updated?.Invoke();
        return _descriptors;
    }

    public async Task<bool> StartAsync(
        StrategyDescriptor descriptor,
        IReadOnlyDictionary<string, double> parameters,
        long periodNs,
        string? symbol = null,
        StrategyExecutionSettings? execution = null,
        CancellationToken cancellationToken = default)
    {
        if (Find(descriptor.Id) is { IsRunning: true })
        {
            throw new InvalidOperationException($"策略 {descriptor.Id} 已在运行");
        }
        execution ??= new StrategyExecutionSettings();
        IStrategyOrderSink? orderSink = null;
        if (execution.Mode != StrategyExecutionMode.Shadow)
        {
            if (string.IsNullOrWhiteSpace(execution.AccountId))
            {
                throw new InvalidOperationException("非影子策略必须绑定交易账户");
            }
            if (execution.Mode == StrategyExecutionMode.Live
                && Environment.GetEnvironmentVariable("TQSDK_ALLOW_STRATEGY_LIVE") != "1")
            {
                throw new InvalidOperationException(
                    "实盘策略默认禁用；确认风险后设置 TQSDK_ALLOW_STRATEGY_LIVE=1");
            }
            orderSink = _sinkFactory?.Invoke(execution)
                        ?? throw new InvalidOperationException("交易执行器不可用，node 未连接？");
        }
        var client = await EnsureHostAsync(cancellationToken).ConfigureAwait(false);
        await _eventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await client.StartAsync(descriptor, parameters, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _eventGate.Release();
        }
        var session = new StrategySession(
            descriptor,
            parameters,
            periodNs,
            new ShadowStrategyAccount(multiplier: _multiplier),
            string.IsNullOrWhiteSpace(symbol) ? null : [symbol.Trim()],
            execution,
            orderSink)
        {
            Status = StrategySessionStatus.Running,
            StartedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        session.AddLog(
            session.StartedAtMs,
            execution.Mode == StrategyExecutionMode.Shadow
                ? "策略已启动（影子模拟，不下单）"
                : $"策略已启动（{execution.Mode} account={execution.AccountId} "
                  + $"max={execution.MaxPosition}）");
        lock (_sessionGate)
        {
            _sessions[descriptor.Id] = session;
        }
        Updated?.Invoke();
        _ = Task.Run(() => WarmUpAsync(session, CancellationToken.None));
        EnsurePolling();
        return true;
    }

    public async Task StopAsync(string strategyId, CancellationToken cancellationToken = default)
    {
        StrategySession? session;
        lock (_sessionGate) session = _sessions.GetValueOrDefault(strategyId);
        if (session is null) return;
        session.Status = StrategySessionStatus.Stopped;
        session.AddLog(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "策略已停止");
        Updated?.Invoke();
        if (_client is not null)
        {
            try
            {
                await _client.StopAsync(strategyId, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Host 可能已退出；本地状态仍然要停下来。
            }
        }
    }

    private async Task WarmUpAsync(StrategySession session, CancellationToken cancellationToken)
    {
        foreach (var symbol in session.Symbols)
        {
            if (cancellationToken.IsCancellationRequested || !session.IsRunning) return;
            try
            {
                var bars = await _loadBars(symbol, session.PeriodNs, cancellationToken)
                    .ConfigureAwait(false);
                session.ReplaceBars(symbol, bars);
                foreach (var bar in bars)
                {
                    if (!session.IsRunning) return;
                    await FeedBarAsync(session, symbol, bar, cancellationToken, historical: true)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                session.Fail("历史预热失败: " + exception.Message);
                Updated?.Invoke();
                return;
            }
        }
        session.IsWarmedUp = true;
        session.AddLog(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "历史预热完成");
        Updated?.Invoke();
    }

    private void EnsurePolling()
    {
        if (_pollTask is { IsCompleted: false }) return;
        _pollCts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollAsync(_pollCts.Token));
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)
                    .ConfigureAwait(false);
                var running = Sessions
                    .Where(item => item.IsRunning && item.IsWarmedUp)
                    .ToArray();
                foreach (var session in running)
                {
                    foreach (var symbol in session.Symbols)
                    {
                        var bars = await _loadBars(symbol, session.PeriodNs, cancellationToken)
                            .ConfigureAwait(false);
                        session.ReplaceBars(symbol, bars);
                        var latest = bars.LastOrDefault();
                        if (latest is null) continue;
                        session.MarkPrice(symbol, latest.Close, latest.TimeMs);
                        foreach (var bar in bars)
                        {
                            if (bar.TimeMs <= session.LastBarMs.GetValueOrDefault(symbol)) continue;
                            await FeedBarAsync(session, symbol, bar, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                }
                Updated?.Invoke();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                AppLog.Warn("Strategy", "strategy poll failed: " + exception.Message);
            }
        }
    }

    private async Task FeedBarAsync(
        StrategySession session,
        string symbol,
        StrategyBar bar,
        CancellationToken cancellationToken,
        bool historical = false)
    {
        if (!session.IsRunning || !session.ShouldAcceptBar(symbol, bar.TimeMs)) return;
        session.MarkPrice(symbol, bar.Close, bar.TimeMs);
        session.AddBar(symbol, bar);
        var client = _client;
        if (client is null) return;
        var position = session.ExecutionPosition(symbol);
        if (session.OrderSink is not null
            && session.Execution.Mode != StrategyExecutionMode.Shadow
            && !string.IsNullOrWhiteSpace(session.Execution.AccountId))
        {
            try
            {
                position = await session.OrderSink.GetNetPositionAsync(
                    session.Execution.AccountId!, symbol, cancellationToken).ConfigureAwait(false);
                session.SetExecutionPosition(symbol, position);
            }
            catch (Exception exception)
            {
                session.AddLog(
                    bar.TimeMs,
                    "读取执行账户持仓失败: " + exception.Message);
            }
        }
        var state = new StrategyState(
            symbol,
            position,
            session.Account.Equity,
            bar.TimeMs);
        var value = new StrategyEvent(StrategyEventKind.Bar, symbol, bar, state);
        StrategyDecision decision;
        await _eventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            decision = await client.SendEventAsync(session.Descriptor.Id, value, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            session.Fail("事件处理失败: " + exception.Message);
            Updated?.Invoke();
            return;
        }
        finally
        {
            _eventGate.Release();
        }
        if (session.Execution.Mode == StrategyExecutionMode.Shadow || session.OrderSink is null)
        {
            session.Apply(decision, bar.TimeMs, symbol);
            return;
        }
        session.ApplyPlotsAndLog(decision, bar.TimeMs);
        if (historical)
        {
            session.RecordSuppressedIntents(
                decision, bar.TimeMs, symbol, "历史预热，不报单");
            return;
        }
        var spec = _instrumentSpec(symbol);
        try
        {
            var records = await _executionEngine.ExecuteAsync(
                session.Descriptor.Id,
                session.Execution,
                session.Execution.AccountId!,
                decision.Intents,
                symbol,
                bar.TimeMs,
                bar.Close,
                spec.PriceTick,
                spec.PriceDecimals,
                session.OrderSink,
                cancellationToken).ConfigureAwait(false);
            session.ApplyExecution(decision, records, bar.TimeMs, symbol);
        }
        catch (Exception exception)
        {
            session.AddLog(bar.TimeMs, "策略执行失败: " + exception.Message);
            session.LastError = exception.Message;
        }
    }

    /// <summary>
    /// 诊断/验收专用：向运行中的 session 注入确定性 live bar，走与轮询完全相同的
    /// 事件→意图→执行路径。仅在 TQSDK_SELFTEST_STRATEGY_INJECT 下由自检调用。
    /// </summary>
    internal async Task InjectBarsForDiagnosticsAsync(
        string strategyId,
        string symbol,
        IReadOnlyList<StrategyBar> bars,
        CancellationToken cancellationToken = default)
    {
        var session = Find(strategyId)
                      ?? throw new InvalidOperationException($"策略 {strategyId} 未运行");
        foreach (var bar in bars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await FeedBarAsync(session, symbol, bar, cancellationToken).ConfigureAwait(false);
        }
        Updated?.Invoke();
    }

    private static string ResolveStrategyDirectory() =>
        Environment.GetEnvironmentVariable("TQSDK_STRATEGY_PLUGINS")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "tqsdk",
            "plugins",
            "strategies");

    private async Task<StrategyHostClient> EnsureHostAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_client is not null) return _client;
        await _hostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is not null) return _client;
            _host = await StrategyHostProcess.StartAsync(
                new StrategyHostProcessOptions
                {
                    StartupTimeout = TimeSpan.FromSeconds(12),
                    UserStrategyDirectory = ResolveStrategyDirectory(),
                },
                cancellationToken).ConfigureAwait(false);
            _client = _host.Client
                      ?? throw new InvalidOperationException("strategy host client missing");
            _descriptors = await _client.ListAsync(cancellationToken).ConfigureAwait(false);
            AppLog.Info(
                "Strategy",
                $"host ready strategies={_descriptors.Count} "
                + $"({string.Join(", ", _descriptors.Select(item => item.Id))})");
            return _client;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Strategy", "strategy host unavailable: " + exception.Message);
            if (_host is not null) await _host.DisposeAsync().ConfigureAwait(false);
            _host = null;
            _client = null;
            throw;
        }
        finally
        {
            _hostGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _pollCts?.Cancel();
        foreach (var session in Sessions)
        {
            session.Status = StrategySessionStatus.Stopped;
        }
        if (_host is not null)
        {
            try
            {
                await _host.Client!.ShutdownAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best effort.
            }
            await _host.DisposeAsync().ConfigureAwait(false);
            _host = null;
            _client = null;
        }
        _pollCts?.Dispose();
        _hostGate.Dispose();
        _eventGate.Dispose();
    }
}
