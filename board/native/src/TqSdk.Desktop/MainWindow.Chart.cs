using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Input;
using TqSdk.Chart.Core;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 主窗口图表部分：周期、pane 配置、指标场景构建、Ctrl+滚轮/副图高度交互。
/// 拆成 partial 文件，目的是让 MainWindow.axaml.cs 只保留启动/交易/工作区装配。
/// 数据流见 board/docs/NATIVE_CODE_MAP.md。
/// </summary>
public partial class MainWindow
{
    // ---- 图表视图配置（周期/pane/叠加指标） -------------------------------
    /// <summary>所有可选周期；平铺按钮与 Ctrl+滚轮都从此表取数。</summary>
    private static readonly (string Label, long DurationNs)[] Periods =
    [
        ("分时", 60_000_000_000),
        ("1m", 60_000_000_000),
        ("3m", 180_000_000_000),
        ("5m", 300_000_000_000),
        ("10m", 600_000_000_000),
        ("15m", 900_000_000_000),
        ("30m", 1_800_000_000_000),
        ("1h", 3_600_000_000_000),
        ("2h", 7_200_000_000_000),
        ("4h", 14_400_000_000_000),
        ("1d", 86_400_000_000_000),
        ("3d", 259_200_000_000_000),
        ("1w", 604_800_000_000_000),
    ];
    private readonly List<Button> _periodButtons = [];
    private readonly HashSet<string> _enabledPanes = ["volume", "rsi"];
    private readonly Dictionary<string, double> _paneWeights = new(StringComparer.Ordinal)
    {
        ["main"] = 4.2,
        ["volume"] = 1.1,
        ["rsi"] = 1.25,
        ["macd"] = 1.25,
        ["atr"] = 1.0,
    };
    private bool _emaOverlay = true;
    private bool _bollOverlay;
    private readonly IndicatorSettingsStore _indicatorSettingsStore = new();
    private IndicatorSettings _indicatorSettings = IndicatorSettings.Default;
    // “1d”在加入分时后位于索引 10；默认仍加载日线。
    private int _periodIndex = 10;
    private bool _historyExhausted;
    private bool _historySelfTestDone;
    private readonly Dictionary<string, List<ChartDrawing>> _chartDrawings = new(StringComparer.Ordinal);
    private readonly ChartDrawingStore _chartDrawingStore = new(
        NativeDataPath("TQSDK_CHART_DRAWINGS", "chart-drawings.json"));

    // ---- 图表数据与场景 ---------------------------------------------------
    private async Task LoadChartAsync(string symbol, string name, bool fit)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var generation = Interlocked.Increment(ref _loadGeneration);
        _historyExhausted = false;
        Chart.HistoryLoading = false;
        var targetPeriod = _periodLabel;
        var targetDuration = _durationNs;
        if (_marketData is null)
        {
            if (_bars is null) ShowScene(_symbol, targetPeriod, [], "offline");
            return;
        }

        try
        {
            var result = await _marketData.GetKlineAsync(symbol, targetDuration, 2_000, width: 2_000);
            for (var attempt = 0; result.Bars.Count == 0 && attempt < 2; attempt++)
            {
                // node 的 kline stream 可能刚收到订阅，首帧为空；短重试避免误报无数据。
                await Task.Delay(300);
                if (generation != Volatile.Read(ref _loadGeneration)) return;
                result = await _marketData.GetKlineAsync(symbol, targetDuration, 2_000, width: 2_000);
            }
            if (generation != Volatile.Read(ref _loadGeneration)) return;
            _symbol = symbol;
            _symbolName = name;
            _periodLabel = targetPeriod;
            _durationNs = targetDuration;
            ChartSymbolText.Text = symbol;
            ChartPeriodText.Text = targetPeriod;
            if (result.Bars.Count == 0)
            {
                ShowScene(symbol, targetPeriod, [], "no-data");
                _historyExhausted = true;
                StatusText.Text = $"{symbol} {targetPeriod} 暂无 K 线数据";
                AppLog.Warn("Chart", $"no bars for {symbol} {targetPeriod} (duration={targetDuration}ns)");
                return;
            }
            ShowScene(
                symbol,
                targetPeriod,
                result.Bars.Select(ToBar).ToArray(),
                result.FromCache ? "cache" : _source,
                fit);
            UpdateStreamSubscription();
            AppLog.Info(
                "Chart",
                $"loaded {symbol} {targetPeriod} bars={result.Bars.Count} "
                + $"cache={result.FromCache} elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}ms");
            if (!_historySelfTestDone
                && Environment.GetEnvironmentVariable("TQSDK_SELFTEST_HISTORY") is { Length: > 0 })
            {
                _historySelfTestDone = true;
                await Task.Delay(300);
                await LoadOlderBarsAsync();
            }
        }
        catch (Exception exception)
        {
            if (generation != Volatile.Read(ref _loadGeneration)) return;
            if (_bars is null)
            {
                ShowScene(symbol, targetPeriod, [], "offline");
            }
            StatusText.Text = $"图表加载失败: {exception.Message}";
            AppLog.Error("Chart", $"load failed {symbol} {targetPeriod}", exception);
        }
    }

    /// <summary>
    /// 将一组 bar 应用到图表。空 bar 表示加载失败/无数据，此时保留空白图，
    /// 绝不回退到随机合成数据。
    /// </summary>
    private void ShowScene(
        string symbol,
        string period,
        IReadOnlyList<Bar> bars,
        string source,
        bool fit = true)
    {
        if (_source != source) AppLog.Info("Chart", $"data source {_source} -> {source}");
        _source = source;
        SetDataSource(source);
        _bars = bars.ToArray();
        ClearPluginOutputs();
        _lastAppliedPrice = null;
        _symbol = symbol;
        Chart.InitialVisibleBars = period == "分时"
            ? Math.Clamp(LatestSessionBars(_bars), 60, 2_000)
            : 180;
        var scene = BuildScene(symbol, period, _bars);
        Chart.SetScene(scene, fit);
        ChartQuoteText.Text = _bars.Length > 0 ? _bars[^1].Close.ToString("F1") : "";
        if (_bars.Length > 0) QueuePluginIndicators(force: true);
        if (!fit || _bars.Length == 0) return;
    }

    private void SetDataSource(string source)
    {
        DataSourceText.Text = source switch
        {
            "cache" => "缓存",
            "offline" => "离线",
            "no-data" => "无数据",
            "initializing" => "连接中",
            _ => "实时",
        };
        DataSourceText.Foreground = source switch
        {
            "offline" => AppTheme.Up,
            "no-data" => AppTheme.Muted,
            "cache" => AppTheme.Gold,
            "initializing" => AppTheme.Muted,
            _ => AppTheme.Down,
        };
    }

    /// <summary>
    /// 由 bar 构造不可变 ChartScene：主图叠加 EMA/BOLL，副图按用户选择加入
    /// 成交量/RSI/MACD/ATR；指标全部在 UI 线程外可复算的纯数组上生成。
    /// </summary>
    private ChartScene BuildScene(
        string symbol,
        string period,
        IReadOnlyList<Bar> bars,
        long? periodNs = null)
    {
        var closes = bars.Select(bar => bar.Close).ToArray();
        var series = new List<ChartSeries>();
        var intraday = period == "分时";
        if (intraday)
        {
            series.Add(new ChartSeries(
                "intraday-price", "main", "价格", ChartSeriesKind.Line,
                closes, AppTheme.Chart.Accent, 1.4));
            series.Add(new ChartSeries(
                "intraday-average", "main", "均价", ChartSeriesKind.Line,
                BuildIntradayAverage(bars), AppTheme.IntradayAverage, 1.1));
        }
        else
        {
            var barCount = bars.Count;
            if (_emaOverlay)
            {
                var emaFast = _indicatorSettings.EmaFast;
                var emaSlow = _indicatorSettings.EmaSlow;
                var fast = PluginOutput("builtin.ema", 0, barCount);
                var slow = PluginOutput("builtin.ema", 1, barCount);
                if (fast is not null)
                {
                    AddStyledSeries(
                        series, "builtin.ema", "ema-fast",
                        $"ema{emaFast}", "main", $"EMA{emaFast}",
                        ChartSeriesKind.Line, fast, AppTheme.EmaFast, 1.2);
                }
                if (slow is not null)
                {
                    AddStyledSeries(
                        series, "builtin.ema", "ema-slow",
                        $"ema{emaSlow}", "main", $"EMA{emaSlow}",
                        ChartSeriesKind.Line, slow, AppTheme.EmaSlow, 1.2);
                }
            }
            if (_bollOverlay)
            {
                var upper = PluginOutput("builtin.boll", 0, barCount);
                var middle = PluginOutput("builtin.boll", 1, barCount);
                var lower = PluginOutput("builtin.boll", 2, barCount);
                if (upper is not null)
                {
                    AddStyledSeries(
                        series, "builtin.boll", "boll-upper", "boll-upper",
                        "main", "BOLL上", ChartSeriesKind.Line, upper, AppTheme.Band, 1);
                }
                if (middle is not null)
                {
                    AddStyledSeries(
                        series, "builtin.boll", "boll-middle", "boll-middle",
                        "main", "BOLL中", ChartSeriesKind.Line, middle, AppTheme.Band, 1);
                }
                if (lower is not null)
                {
                    AddStyledSeries(
                        series, "builtin.boll", "boll-lower", "boll-lower",
                        "main", "BOLL下", ChartSeriesKind.Line, lower, AppTheme.Band, 1);
                }
            }
            if (_enabledPanes.Contains("rsi"))
            {
                var rsiPeriod = _indicatorSettings.RsiPeriod;
                var rsi = PluginOutput("builtin.rsi", 0, barCount);
                if (rsi is not null)
                {
                    AddStyledSeries(
                        series, "builtin.rsi", "rsi", $"rsi{rsiPeriod}",
                        "rsi", $"RSI{rsiPeriod}", ChartSeriesKind.Line,
                        rsi, AppTheme.Oscillator, 1.2);
                }
            }
            if (_enabledPanes.Contains("macd"))
            {
                var histogram = PluginOutput("builtin.macd", 0, barCount);
                var dif = PluginOutput("builtin.macd", 1, barCount);
                var dea = PluginOutput("builtin.macd", 2, barCount);
                var histogramConfig = FindOutputConfig("builtin.macd", "macd-hist");
                if (histogram is not null && histogramConfig?.Visible != false)
                {
                    var upColor = ResolveOutputColor(histogramConfig, AppTheme.Chart.Up);
                    var downColor = ResolveOutputColor(histogramConfig, AppTheme.Chart.Down);
                    var width = histogramConfig?.LineWidth ?? 1;
                    var histogramUp = histogram
                        .Select(value => value > 0 ? value : double.NaN)
                        .ToArray();
                    var histogramDown = histogram
                        .Select(value => value < 0 ? value : double.NaN)
                        .ToArray();
                    series.Add(new ChartSeries(
                        "macd-hist-up", "macd", "MACD柱", ChartSeriesKind.Histogram,
                        histogramUp, upColor, width));
                    series.Add(new ChartSeries(
                        "macd-hist-down", "macd", "MACD柱", ChartSeriesKind.Histogram,
                        histogramDown, downColor, width));
                }
                if (dif is not null)
                {
                    AddStyledSeries(
                        series, "builtin.macd", "macd-dif", "macd-dif",
                        "macd", "DIF", ChartSeriesKind.Line, dif, AppTheme.MacdDif, 1.1);
                }
                if (dea is not null)
                {
                    AddStyledSeries(
                        series, "builtin.macd", "macd-dea", "macd-dea",
                        "macd", "DEA", ChartSeriesKind.Line, dea, AppTheme.MacdDea, 1.1);
                }
            }
            if (_enabledPanes.Contains("atr"))
            {
                var atrPeriod = _indicatorSettings.AtrPeriod;
                var atr = PluginOutput("builtin.atr", 0, barCount);
                if (atr is not null)
                {
                    AddStyledSeries(
                        series, "builtin.atr", "atr", $"atr{atrPeriod}",
                        "atr", $"ATR{atrPeriod}", ChartSeriesKind.Line,
                        atr, AppTheme.AtrLine, 1.2);
                }
            }
            AddCustomIndicatorSeries(series, barCount);
        }
        var decimals = _catalog?.Find(symbol)?.PriceDecs ?? 1;
        return new ChartScene
        {
            Symbol = symbol,
            PeriodLabel = period,
            PeriodNs = periodNs ?? _durationNs,
            PriceDecimals = Math.Clamp(decimals, 0, 4),
            IsIntraday = intraday,
            Bars = bars,
            Panes = intraday
                ? BuildPanes().Where(pane => pane.Id is "main" or "volume").ToArray()
                : BuildPanes(),
            Series = series,
            Drawings = CurrentDrawings(symbol, period),
        };
    }

    private void ApplyLiveQuote()
    {
        if (_bars is null || _bars.Length == 0) return;
        if (!_quoteBook.TryGet(_symbol, out var quote)
            || quote?.LastPrice is not double last
            || last <= 0)
        {
            return;
        }
        if (_lastAppliedPrice is double previous && Math.Abs(previous - last) < 1e-9) return;
        _lastAppliedPrice = last;
        if (_liveQuoteLogged.Add(_symbol))
        {
            AppLog.Info("Chart", $"first live quote {_symbol} last={last}");
        }
        var change = quote.PreSettlement is > 0
            ? (last - quote.PreSettlement.Value) / quote.PreSettlement.Value * 100
            : (double?)null;
        SetText(
            ChartQuoteText,
            change is null
                ? last.ToString("F1")
                : $"{last:F1}  {change:+0.00;-0.00;0.00}%");
        var bars = (Bar[])_bars.Clone();
        var lastBar = bars[^1];
        bars[^1] = lastBar with
        {
            Close = last,
            High = Math.Max(lastBar.High, last),
            Low = Math.Min(lastBar.Low, last),
        };
        _bars = bars;
        Chart.SetScene(BuildScene(_symbol, _periodLabel, bars), fit: false);
        QueuePluginIndicators(force: false);
    }

    /// <summary>
    /// 供 WorkspaceWindow 的图表组件采样当前场景。工作区每 500ms 调用一次；
    /// 空数据时返回空场景而不是合成行情。
    /// </summary>
    internal ChartScene CreateChartSceneSnapshot() =>
        BuildScene(_symbol, _periodLabel, _bars ?? []);

    private void BuildPeriodStrip()
    {
        PeriodStrip.Children.Clear();
        _periodButtons.Clear();
        for (var index = 0; index < Periods.Length; index++)
        {
            var button = new Button
            {
                Content = Periods[index].Label,
                Tag = index,
            };
            button.Classes.Add("period");
            button.Click += (_, _) => SetPeriodIndex((int)button.Tag!, load: true);
            _periodButtons.Add(button);
            PeriodStrip.Children.Add(button);
        }
        SetPeriodIndex(_periodIndex, load: false);
    }

    private void SetPeriodIndex(int index, bool load)
    {
        index = Math.Clamp(index, 0, Periods.Length - 1);
        var changed = index != _periodIndex || _periodLabel != Periods[index].Label;
        _periodIndex = index;
        _periodLabel = Periods[index].Label;
        _durationNs = Periods[index].DurationNs;
        ChartPeriodText.Text = _periodLabel;
        for (var buttonIndex = 0; buttonIndex < _periodButtons.Count; buttonIndex++)
        {
            var button = _periodButtons[buttonIndex];
            if (buttonIndex == index)
            {
                button.Classes.Add("active");
            }
            else
            {
                button.Classes.Remove("active");
            }
        }
        if (load && changed && _loaded)
        {
            AppLog.Info("Chart", $"period switch -> {_periodLabel} ({_durationNs}ns)");
            _ = LoadChartAsync(_symbol, _symbolName, fit: true);
        }
    }

    /// <summary>
    /// 主图 Ctrl+滚轮调用的周期步进。direction=-1 为更短周期，+1 为更长周期。
    /// </summary>
    internal void StepPeriod(int direction) => SetPeriodIndex(_periodIndex + direction, load: true);

    /// <summary>启动时恢复指标参数与叠加/副图开关。</summary>
    private void LoadIndicatorSettings()
    {
        _indicatorSettings = _indicatorSettingsStore.Load();
        _emaOverlay = _indicatorSettings.EmaOverlay;
        _bollOverlay = _indicatorSettings.BollOverlay;
        _enabledPanes.Clear();
        if (_indicatorSettings.VolumePane) _enabledPanes.Add("volume");
        if (_indicatorSettings.RsiPane) _enabledPanes.Add("rsi");
        if (_indicatorSettings.MacdPane) _enabledPanes.Add("macd");
        if (_indicatorSettings.AtrPane) _enabledPanes.Add("atr");
        LoadPluginIndicatorSettings();
    }

    /// <summary>开关变化时只更新可见性字段，不改动周期参数。</summary>
    private void PersistIndicatorVisibility()
    {
        _indicatorSettings = _indicatorSettings with
        {
            EmaOverlay = _emaOverlay,
            BollOverlay = _bollOverlay,
            VolumePane = _enabledPanes.Contains("volume"),
            RsiPane = _enabledPanes.Contains("rsi"),
            MacdPane = _enabledPanes.Contains("macd"),
            AtrPane = _enabledPanes.Contains("atr"),
        };
        _indicatorSettingsStore.Save(_indicatorSettings);
    }

    private async Task PromptDrawingTextAsync()
    {
        var text = await TextPromptWindow.ShowAsync(this, "文字标注", "标注");
        if (string.IsNullOrWhiteSpace(text)) return;
        SetChartDrawingTool(ChartDrawingTool.Text, text);
    }

    private static string DrawingKey(string symbol, string period) => symbol + "\n" + period;

    private IReadOnlyList<ChartDrawing> CurrentDrawings(string symbol, string period) =>
        _chartDrawings.TryGetValue(DrawingKey(symbol, period), out var drawings)
            ? drawings
            : [];

    private void LoadChartDrawings()
    {
        _chartDrawings.Clear();
        foreach (var (key, drawings) in _chartDrawingStore.Load().Drawings)
        {
            if (drawings.Count > 0) _chartDrawings[key] = drawings;
        }
    }

    private void SaveChartDrawings() =>
        _chartDrawingStore.Save(new ChartDrawingState { Drawings = _chartDrawings });

    private void AddChartDrawing(ChartDrawing drawing)
    {
        var key = DrawingKey(_symbol, _periodLabel);
        if (!_chartDrawings.TryGetValue(key, out var drawings))
        {
            drawings = [];
            _chartDrawings[key] = drawings;
        }
        drawings.Add(drawing);
        SaveChartDrawings();
        Chart.SetScene(BuildScene(_symbol, _periodLabel, _bars ?? []), fit: false);
        StatusText.Text = "已添加绘图";
    }

    private void SetChartDrawingTool(ChartDrawingTool tool, string text = "标注")
    {
        if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
        Chart.DrawingTool = tool;
        Chart.DrawingText = text;
        StatusText.Text = tool switch
        {
            ChartDrawingTool.None => "绘图工具已关闭",
            ChartDrawingTool.HorizontalLine => "水平线：在图表上点击",
            ChartDrawingTool.TrendLine => "趋势线：拖动两个点",
            ChartDrawingTool.Fibonacci => "斐波那契：拖动两个点",
            ChartDrawingTool.Text => "文字：在图表上点击",
            _ => "",
        };
    }

    private void ClearChartDrawings()
    {
        _chartDrawings.Remove(DrawingKey(_symbol, _periodLabel));
        SaveChartDrawings();
        Chart.SetScene(BuildScene(_symbol, _periodLabel, _bars ?? []), fit: false);
        StatusText.Text = "已清除当前图表绘图";
    }

    private static Button DrawingButton(string text, Action action)
    {
        var button = new Button
        {
            Content = text,
            FontSize = UiTokens.Fonts.Label,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Height = 24,
        };
        button.Click += (_, _) => action();
        return button;
    }

    private void BuildPaneMenu()
    {
        var panel = new StackPanel { Spacing = 3, MinWidth = 200 };
        panel.Children.Add(MenuLabel("主图叠加"));
        AddIndicatorRow(
            panel,
            $"EMA {_indicatorSettings.EmaFast} / {_indicatorSettings.EmaSlow}",
            _emaOverlay,
            enabled =>
            {
                _emaOverlay = enabled;
                PersistIndicatorVisibility();
                RebuildChartScene();
            },
            () => _ = EditBuiltinIndicatorAsync("builtin.ema"));
        AddIndicatorRow(
            panel,
            $"BOLL {_indicatorSettings.BollPeriod} / {_indicatorSettings.BollMultiplier:0.#}",
            _bollOverlay,
            enabled =>
            {
                _bollOverlay = enabled;
                PersistIndicatorVisibility();
                RebuildChartScene();
            },
            () => _ = EditBuiltinIndicatorAsync("builtin.boll"));
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(2, 3),
            Background = AppTheme.Border,
        });
        panel.Children.Add(MenuLabel("副图"));
        AddPaneCheck(panel, "成交量", _enabledPanes.Contains("volume"), enabled => TogglePane("volume", enabled));
        AddIndicatorRow(
            panel,
            $"RSI {_indicatorSettings.RsiPeriod}",
            _enabledPanes.Contains("rsi"),
            enabled => TogglePane("rsi", enabled),
            () => _ = EditBuiltinIndicatorAsync("builtin.rsi"));
        AddIndicatorRow(
            panel,
            $"MACD {_indicatorSettings.MacdFast} / {_indicatorSettings.MacdSlow} / {_indicatorSettings.MacdSignal}",
            _enabledPanes.Contains("macd"),
            enabled => TogglePane("macd", enabled),
            () => _ = EditBuiltinIndicatorAsync("builtin.macd"));
        AddIndicatorRow(
            panel,
            $"ATR {_indicatorSettings.AtrPeriod}",
            _enabledPanes.Contains("atr"),
            enabled => TogglePane("atr", enabled),
            () => _ = EditBuiltinIndicatorAsync("builtin.atr"));
        var customDescriptors = _indicatorDescriptors.Values
            .Where(descriptor => !descriptor.Id.StartsWith("builtin.", StringComparison.Ordinal))
            .OrderBy(descriptor => descriptor.Name, StringComparer.Ordinal)
            .ToArray();
        if (customDescriptors.Length > 0)
        {
            panel.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(2, 3),
                Background = AppTheme.Border,
            });
            panel.Children.Add(MenuLabel("插件指标"));
            foreach (var descriptor in customDescriptors)
            {
                AddIndicatorRow(
                    panel,
                    descriptor.Name,
                    _customIndicatorIds.Contains(descriptor.Id),
                    enabled => ToggleCustomIndicator(descriptor.Id, enabled),
                    () => _ = EditCustomIndicatorAsync(descriptor));
            }
        }
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(2, 3),
            Background = AppTheme.Border,
        });
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(2, 3),
            Background = AppTheme.Border,
        });
        panel.Children.Add(MenuLabel("绘图"));
        panel.Children.Add(DrawingButton("水平线", () => SetChartDrawingTool(ChartDrawingTool.HorizontalLine)));
        panel.Children.Add(DrawingButton("趋势线", () => SetChartDrawingTool(ChartDrawingTool.TrendLine)));
        panel.Children.Add(DrawingButton("斐波那契", () => SetChartDrawingTool(ChartDrawingTool.Fibonacci)));
        panel.Children.Add(DrawingButton("文字标注", () =>
        {
            if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
            _ = PromptDrawingTextAsync();
        }));
        panel.Children.Add(DrawingButton("选择/平移", () => SetChartDrawingTool(ChartDrawingTool.None)));
        panel.Children.Add(DrawingButton("清除绘图", ClearChartDrawings));
        var importButton = new Button
        {
            Content = "导入指标源码…",
            FontSize = UiTokens.Fonts.Label,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Height = 26,
        };
        importButton.Click += async (_, _) => await ImportIndicatorSourceAsync();
        panel.Children.Add(importButton);
        var managerButton = new Button
        {
            Content = "插件管理…",
            FontSize = UiTokens.Fonts.Label,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Height = 26,
        };
        managerButton.Click += async (_, _) =>
        {
            if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
            await PluginManagerWindow.ShowAsync(this);
        };
        panel.Children.Add(managerButton);
        var cacheButton = new Button
        {
            Content = "缓存管理…",
            FontSize = UiTokens.Fonts.Label,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Height = 26,
        };
        cacheButton.Click += async (_, _) =>
        {
            if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
            await CacheManagerWindow.ShowAsync(this, _cache);
        };
        panel.Children.Add(cacheButton);
        PaneMenuButton.Flyout = new Flyout { Content = panel };
    }

    private static TextBlock MenuLabel(string text) => new()
    {
        Text = text,
        FontSize = UiTokens.Fonts.Caption,
        Foreground = AppTheme.Muted,
        Margin = new Thickness(2, 2, 0, 1),
    };

    private static void AddIndicatorRow(
        StackPanel panel,
        string label,
        bool initial,
        Action<bool> changed,
        Action configure)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 1),
        };
        var check = new CheckBox
        {
            Content = label,
            IsChecked = initial,
            FontSize = UiTokens.Fonts.Label,
            Margin = new Thickness(0),
        };
        check.Click += (_, _) => changed(check.IsChecked == true);
        var button = new Button
        {
            Content = "设置",
            Width = 44,
            Height = 22,
            Padding = new Thickness(0),
            FontSize = UiTokens.Fonts.Caption,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
        };
        button.Click += (_, _) => configure();
        row.Children.Add(check);
        row.Children.Add(button);
        Grid.SetColumn(button, 1);
        panel.Children.Add(row);
    }

    private static void AddPaneCheck(
        StackPanel panel,
        string label,
        bool initial,
        Action<bool> changed)
    {
        var check = new CheckBox
        {
            Content = label,
            IsChecked = initial,
            FontSize = UiTokens.Fonts.Label,
            Margin = new Thickness(0),
        };
        check.Click += (_, _) => changed(check.IsChecked == true);
        panel.Children.Add(check);
    }

    private void TogglePane(string id, bool enabled)
    {
        if (enabled) _enabledPanes.Add(id);
        else _enabledPanes.Remove(id);
        PersistIndicatorVisibility();
        AppLog.Info("Chart", $"pane '{id}' {(enabled ? "enabled" : "disabled")}");
        RebuildChartScene();
        QueuePluginIndicators(force: true);
    }

    /// <summary>
    /// 接收图表拖拽分隔条后的像素高度，转成 BuildPanes 中对应 pane 的权重。
    /// 使用高度作为权重可以保持当前布局比例，再由 layout 引擎归一化。
    /// </summary>
    internal void ResizeChartPanes(IReadOnlyList<double> heights)
    {
        var panes = BuildPanes();
        for (var index = 0; index < panes.Count && index < heights.Count; index++)
        {
            _paneWeights[panes[index].Id] = Math.Max(0.4, heights[index]);
        }
        RebuildChartScene();
    }

    private void RebuildChartScene()
    {
        if (_bars is null) return;
        Chart.SetScene(BuildScene(_symbol, _periodLabel, _bars), fit: false);
    }

    /// <summary>
    /// 按固定顺序生成 pane 列表。顺序必须与 TqChartControl 拖拽分隔条时
    /// 发出的 heights 下标一致。
    /// </summary>
    private List<ChartPane> BuildPanes()
    {
        var panes = new List<ChartPane>
        {
            new(
                "main",
                _periodLabel == "分时" ? "分时价格 · 均价" : MainPaneTitle(),
                ChartPaneKind.Main,
                PaneWeight("main")),
        };
        if (_enabledPanes.Contains("volume"))
            panes.Add(new ChartPane("volume", "成交量", ChartPaneKind.Volume, PaneWeight("volume")));
        if (_enabledPanes.Contains("rsi"))
            panes.Add(new ChartPane("rsi", $"RSI {_indicatorSettings.RsiPeriod}", ChartPaneKind.Sub, PaneWeight("rsi")));
        if (_enabledPanes.Contains("macd"))
            panes.Add(new ChartPane(
                "macd",
                $"MACD {_indicatorSettings.MacdFast} / {_indicatorSettings.MacdSlow} / {_indicatorSettings.MacdSignal}",
                ChartPaneKind.Sub,
                PaneWeight("macd")));
        if (_enabledPanes.Contains("atr"))
            panes.Add(new ChartPane("atr", $"ATR {_indicatorSettings.AtrPeriod}", ChartPaneKind.Sub, PaneWeight("atr")));
        AddCustomIndicatorPanes(panes);
        return panes;
    }

    private double PaneWeight(string id) => _paneWeights.TryGetValue(id, out var weight) ? weight : 1;

    private string MainPaneTitle() => (_emaOverlay, _bollOverlay) switch
    {
        (true, true) =>
            $"EMA {_indicatorSettings.EmaFast}/{_indicatorSettings.EmaSlow} · "
            + $"BOLL {_indicatorSettings.BollPeriod}/{_indicatorSettings.BollMultiplier:0.#}",
        (true, false) => $"EMA {_indicatorSettings.EmaFast}/{_indicatorSettings.EmaSlow}",
        (false, true) => $"BOLL {_indicatorSettings.BollPeriod}/{_indicatorSettings.BollMultiplier:0.#}",
        _ => "主图",
    };

    private void ApplyIndicatorSettings(IndicatorSettings settings, bool persist)
    {
        _indicatorSettings = settings.Normalized() with
        {
            EmaOverlay = _emaOverlay,
            BollOverlay = _bollOverlay,
            VolumePane = _enabledPanes.Contains("volume"),
            RsiPane = _enabledPanes.Contains("rsi"),
            MacdPane = _enabledPanes.Contains("macd"),
            AtrPane = _enabledPanes.Contains("atr"),
        };
        if (persist) _indicatorSettingsStore.Save(_indicatorSettings);
        BuildPaneMenu();
        RebuildChartScene();
        QueuePluginIndicators(force: true);
        var value = _indicatorSettings;
        AppLog.Info(
            "Chart",
            $"indicator settings ema={value.EmaFast}/{value.EmaSlow} "
            + $"boll={value.BollPeriod}/{value.BollMultiplier:0.#} rsi={value.RsiPeriod} "
            + $"macd={value.MacdFast}/{value.MacdSlow}/{value.MacdSignal} atr={value.AtrPeriod}");
    }

    /// <summary>
    /// 图表拖到最左端时加载更早一页 K 线。先保留当前视口对应的 bar 索引，
    /// prepend 后平移 StartIndex，避免画面跳回最新。
    /// </summary>
    private async Task LoadOlderBarsAsync()
    {
        if (_historyExhausted || _bars is null || _bars.Length == 0 || _marketData is null)
        {
            Chart.HistoryLoading = false;
            return;
        }

        var symbol = _symbol;
        var duration = _durationNs;
        var period = _periodLabel;
        var generation = Volatile.Read(ref _loadGeneration);
        var before = TqTime.ToNanoseconds(_bars[0].TimeMs);
        try
        {
            StatusText.Text = "加载更早 K 线...";
            var result = await _marketData.GetKlineAsync(symbol, duration, 500, before: before);
            if (generation != Volatile.Read(ref _loadGeneration)
                || symbol != _symbol
                || duration != _durationNs)
            {
                return;
            }

            var known = new HashSet<long>(_bars.Select(bar => bar.TimeMs));
            var older = result.Bars
                .Select(ToBar)
                .Where(bar => bar.TimeMs < _bars[0].TimeMs && known.Add(bar.TimeMs))
                .OrderBy(bar => bar.TimeMs)
                .ToArray();
            if (older.Length == 0)
            {
                _historyExhausted = true;
                StatusText.Text = "已到历史起点";
                AppLog.Info("Chart", $"history exhausted {symbol} {period} before={before}");
                return;
            }

            var oldStart = Chart.Viewport.StartIndex;
            var oldVisible = Chart.Viewport.VisibleCount;
            var merged = new Bar[older.Length + _bars.Length];
            older.CopyTo(merged, 0);
            _bars.CopyTo(merged, older.Length);
            _bars = merged;
            Chart.SetScene(BuildScene(symbol, period, _bars), fit: false);
            var reveal = Math.Min(older.Length, Math.Max(1, oldVisible * 0.25));
            Chart.Viewport.StartIndex = Math.Max(0, oldStart + older.Length - reveal);
            Chart.Viewport.VisibleCount = oldVisible;
            Chart.Viewport.Clamp(_bars.Length);
            Chart.InvalidateVisual();
            StatusText.Text = $"已加载 {older.Length} 根更早 K 线 · 共 {_bars.Length} 根";
            AppLog.Info(
                "Chart",
                $"history loaded {symbol} {period} +{older.Length} bars total={_bars.Length} "
                + $"start={Chart.Viewport.StartIndex:F1} visible={Chart.Viewport.VisibleCount:F1} before={before}");
        }
        catch (Exception exception)
        {
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                StatusText.Text = "加载历史失败: " + exception.Message;
                AppLog.Warn("Chart", $"history load failed {symbol} {period}", exception);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                Chart.HistoryLoading = false;
            }
        }
    }

    /// <summary>最新交易日的 1 分钟 bar 数；分时首次显示只看当天，滚轮缩小后自然展开多日。</summary>
    private static int LatestSessionBars(IReadOnlyList<Bar> bars) =>
        TradingDay.LatestSessionBars(bars);

    /// <summary>按交易日重置的成交量加权均价，用于分时图均价线。</summary>
    private static double[] BuildIntradayAverage(IReadOnlyList<Bar> bars) =>
        TradingDay.BuildVwap(bars);

    private static DateOnly LocalDate(long timeMs) =>
        DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(timeMs).LocalDateTime);

    private static Bar ToBar(KlineBarDto bar) =>
        new(
            TqTime.ToMilliseconds(bar.DateTime),
            bar.Open,
            bar.High,
            bar.Low,
            bar.Close,
            bar.Volume);

}
