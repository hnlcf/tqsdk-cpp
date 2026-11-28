using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TqSdk.Chart.Core;
using TqSdk.Indicator.Contracts;
using TqSdk.IndicatorHost.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 图表指标托管：客户端只负责收集 bars/参数、异步调用独立 IndicatorHost，
/// 并把返回的通道缓存成 ChartSeries 数据。
/// </summary>
public partial class MainWindow
{
    private readonly object _indicatorHostGate = new();
    private readonly Dictionary<string, double[][]> _indicatorOutputs =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _customIndicatorIds = new(StringComparer.Ordinal);
    private readonly PluginIndicatorSettingsStore _pluginSettingsStore = new();
    private PluginIndicatorSettings _pluginSettings = PluginIndicatorSettings.Empty;
    private IReadOnlyDictionary<string, IndicatorDescriptor> _indicatorDescriptors =
        new Dictionary<string, IndicatorDescriptor>(StringComparer.Ordinal);
    private IndicatorHostProcess? _indicatorHost;
    private IndicatorHostClient? _indicatorClient;
    private Task<IndicatorHostClient?>? _indicatorHostTask;
    private DateTime _indicatorRetryAfterUtc;
    private DateTime _nextIndicatorRequestUtc;
    private int _indicatorRequestGeneration;
    private bool _indicatorHostFailureLogged;

    private sealed record PluginRequest(
        IndicatorDescriptor Descriptor,
        Dictionary<string, double> Parameters);

    private void QueuePluginIndicators(bool force)
    {
        if (_periodLabel == "分时" || _bars is null || _bars.Length == 0) return;
        var now = DateTime.UtcNow;
        if (!force && now < _nextIndicatorRequestUtc) return;
        _nextIndicatorRequestUtc = now.AddMilliseconds(750);

        var bars = (Bar[])_bars.Clone();
        var symbol = _symbol;
        var period = _periodLabel;
        var generation = ++_indicatorRequestGeneration;
        _ = EnsureIndicatorHostAsync();
        var requests = BuildPluginRequests();
        if (requests.Count == 0)
        {
            // host 尚未返回 descriptor；ready 后会重新入队。
            return;
        }
        _ = ComputePluginIndicatorsAsync(
            symbol,
            period,
            bars,
            requests,
            generation);
    }

    private List<PluginRequest> BuildPluginRequests()
    {
        Dictionary<string, IndicatorDescriptor> descriptors;
        lock (_indicatorHostGate)
        {
            descriptors = new Dictionary<string, IndicatorDescriptor>(
                _indicatorDescriptors,
                StringComparer.Ordinal);
        }
        var requests = new List<PluginRequest>();
        void Add(string id, Dictionary<string, double> parameters)
        {
            if (descriptors.TryGetValue(id, out var descriptor))
            {
                requests.Add(new PluginRequest(descriptor, parameters));
            }
        }

        if (_emaOverlay)
        {
            Add("builtin.ema", new Dictionary<string, double>
            {
                ["fast"] = _indicatorSettings.EmaFast,
                ["slow"] = _indicatorSettings.EmaSlow,
            });
        }
        if (_bollOverlay)
        {
            Add("builtin.boll", new Dictionary<string, double>
            {
                ["period"] = _indicatorSettings.BollPeriod,
                ["multiplier"] = _indicatorSettings.BollMultiplier,
            });
        }
        if (_enabledPanes.Contains("rsi"))
        {
            Add("builtin.rsi", new Dictionary<string, double>
            {
                ["period"] = _indicatorSettings.RsiPeriod,
            });
        }
        if (_enabledPanes.Contains("macd"))
        {
            Add("builtin.macd", new Dictionary<string, double>
            {
                ["fast"] = _indicatorSettings.MacdFast,
                ["slow"] = _indicatorSettings.MacdSlow,
                ["signal"] = _indicatorSettings.MacdSignal,
            });
        }
        if (_enabledPanes.Contains("atr"))
        {
            Add("builtin.atr", new Dictionary<string, double>
            {
                ["period"] = _indicatorSettings.AtrPeriod,
            });
        }
        foreach (var pluginId in _customIndicatorIds)
        {
            if (descriptors.TryGetValue(pluginId, out var descriptor)
                && !descriptor.Id.StartsWith("builtin.", StringComparison.Ordinal))
            {
                var configured = _pluginSettings.Find(pluginId)?.Parameters;
                var parameters = configured is not null
                    ? new Dictionary<string, double>(configured, StringComparer.Ordinal)
                    : PluginIndicatorSettings.DefaultParameters(descriptor);
                requests.Add(new PluginRequest(descriptor, parameters));
            }
        }
        return requests;
    }

    private Task<IndicatorHostClient?> EnsureIndicatorHostAsync()
    {
        lock (_indicatorHostGate)
        {
            if (_indicatorClient is not null) return Task.FromResult<IndicatorHostClient?>(_indicatorClient);
            if (_indicatorHostTask is { IsCompleted: true } && _indicatorClient is null)
            {
                if (DateTime.UtcNow < _indicatorRetryAfterUtc) return Task.FromResult<IndicatorHostClient?>(null);
                _indicatorHostTask = null;
            }
            return _indicatorHostTask ??= StartIndicatorHostCoreAsync();
        }
    }

    private async Task<IndicatorHostClient?> StartIndicatorHostCoreAsync()
    {
        IndicatorHostProcess? host = null;
        try
        {
            host = await IndicatorHostProcess.StartAsync(
                new IndicatorHostProcessOptions
                {
                    StartupTimeout = TimeSpan.FromSeconds(12),
                });
            host.LogLine += (_, line) => AppLog.Info("IndicatorHost", line);
            var (descriptors, loadErrors) = await host.Client!.ListDetailedAsync();
            if (loadErrors.Length > 0)
            {
                AppLog.Warn(
                    "Indicator",
                    "plugin load errors: " + string.Join(" | ", loadErrors));
            }
            lock (_indicatorHostGate)
            {
                _indicatorDescriptors = descriptors.ToDictionary(
                    descriptor => descriptor.Id,
                    StringComparer.Ordinal);
                _indicatorHost = host;
                _indicatorClient = host.Client;
            }
            _indicatorHostFailureLogged = false;
            AppLog.Info(
                "Indicator",
                $"host ready plugins={descriptors.Length} "
                + $"({string.Join(", ", descriptors.Select(descriptor => descriptor.Id))})");
            Dispatcher.UIThread.Post(() =>
            {
                SyncPluginSettingsWithDescriptors();
                BuildPaneMenu();
                if (_bars is { Length: > 0 }) QueuePluginIndicators(force: true);
            });
            return host.Client;
        }
        catch (Exception exception)
        {
            if (!_indicatorHostFailureLogged)
            {
                _indicatorHostFailureLogged = true;
                AppLog.Warn("Indicator", $"host unavailable: {exception.Message}");
            }
            _indicatorRetryAfterUtc = DateTime.UtcNow.AddSeconds(5);
            if (host is not null) await host.DisposeAsync();
            lock (_indicatorHostGate)
            {
                _indicatorHost = null;
                _indicatorClient = null;
                _indicatorDescriptors = new Dictionary<string, IndicatorDescriptor>(StringComparer.Ordinal);
            }
            return null;
        }
    }

    private async Task ComputePluginIndicatorsAsync(
        string symbol,
        string period,
        Bar[] bars,
        List<PluginRequest> requests,
        int generation)
    {
        var client = await EnsureIndicatorHostAsync();
        if (client is null) return;
        var indicatorBars = bars
            .Select(bar => new IndicatorBar(
                bar.TimeMs,
                bar.Open,
                bar.High,
                bar.Low,
                bar.Close,
                bar.Volume))
            .ToArray();
        var results = new Dictionary<string, double[][]>(StringComparer.Ordinal);
        var barVersion = bars[^1].TimeMs;
        foreach (var request in requests)
        {
            if (generation != Volatile.Read(ref _indicatorRequestGeneration)) return;
            try
            {
                var outputs = await client.ComputeAsync(
                    request.Descriptor,
                    indicatorBars,
                    request.Parameters,
                    barVersion);
                if (outputs.Length == 0
                    || outputs.Any(output => output.Length != indicatorBars.Length))
                {
                    AppLog.Warn("Indicator", $"{request.Descriptor.Id} returned invalid output shape");
                    continue;
                }
                results[request.Descriptor.Id] = outputs;
            }
            catch (Exception exception)
            {
                AppLog.Warn("Indicator", $"{request.Descriptor.Id} compute failed: {exception.Message}");
                break;
            }
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != Volatile.Read(ref _indicatorRequestGeneration)) return;
            if (_symbol != symbol || _periodLabel != period || _bars is null
                || _bars.Length != bars.Length
                || _bars[^1].TimeMs != bars[^1].TimeMs)
            {
                return;
            }
            _indicatorOutputs.Clear();
            foreach (var pair in results) _indicatorOutputs[pair.Key] = pair.Value;
            RebuildChartScene();
        });
    }

    private Dictionary<string, double> BuiltinParameters(string pluginId) =>
        pluginId switch
        {
            "builtin.ema" => new Dictionary<string, double>
            {
                ["fast"] = _indicatorSettings.EmaFast,
                ["slow"] = _indicatorSettings.EmaSlow,
            },
            "builtin.boll" => new Dictionary<string, double>
            {
                ["period"] = _indicatorSettings.BollPeriod,
                ["multiplier"] = _indicatorSettings.BollMultiplier,
            },
            "builtin.rsi" => new Dictionary<string, double>
            {
                ["period"] = _indicatorSettings.RsiPeriod,
            },
            "builtin.macd" => new Dictionary<string, double>
            {
                ["fast"] = _indicatorSettings.MacdFast,
                ["slow"] = _indicatorSettings.MacdSlow,
                ["signal"] = _indicatorSettings.MacdSignal,
            },
            "builtin.atr" => new Dictionary<string, double>
            {
                ["period"] = _indicatorSettings.AtrPeriod,
            },
            _ => [],
        };

    private bool BuiltinEnabled(string pluginId) =>
        pluginId switch
        {
            "builtin.ema" => _emaOverlay,
            "builtin.boll" => _bollOverlay,
            "builtin.rsi" => _enabledPanes.Contains("rsi"),
            "builtin.macd" => _enabledPanes.Contains("macd"),
            "builtin.atr" => _enabledPanes.Contains("atr"),
            _ => false,
        };

    private void SetBuiltinEnabled(string pluginId, bool enabled)
    {
        switch (pluginId)
        {
            case "builtin.ema":
                _emaOverlay = enabled;
                break;
            case "builtin.boll":
                _bollOverlay = enabled;
                break;
            case "builtin.rsi":
                if (enabled) _enabledPanes.Add("rsi");
                else _enabledPanes.Remove("rsi");
                break;
            case "builtin.macd":
                if (enabled) _enabledPanes.Add("macd");
                else _enabledPanes.Remove("macd");
                break;
            case "builtin.atr":
                if (enabled) _enabledPanes.Add("atr");
                else _enabledPanes.Remove("atr");
                break;
        }
    }

    private void ApplyBuiltinParameters(
        string pluginId,
        IReadOnlyDictionary<string, double> parameters)
    {
        double Value(string key, double fallback) =>
            parameters.TryGetValue(key, out var value) ? value : fallback;

        _indicatorSettings = (pluginId switch
        {
            "builtin.ema" => _indicatorSettings with
            {
                EmaFast = (int)Value("fast", _indicatorSettings.EmaFast),
                EmaSlow = (int)Value("slow", _indicatorSettings.EmaSlow),
            },
            "builtin.boll" => _indicatorSettings with
            {
                BollPeriod = (int)Value("period", _indicatorSettings.BollPeriod),
                BollMultiplier = Value("multiplier", _indicatorSettings.BollMultiplier),
            },
            "builtin.rsi" => _indicatorSettings with
            {
                RsiPeriod = (int)Value("period", _indicatorSettings.RsiPeriod),
            },
            "builtin.macd" => _indicatorSettings with
            {
                MacdFast = (int)Value("fast", _indicatorSettings.MacdFast),
                MacdSlow = (int)Value("slow", _indicatorSettings.MacdSlow),
                MacdSignal = (int)Value("signal", _indicatorSettings.MacdSignal),
            },
            "builtin.atr" => _indicatorSettings with
            {
                AtrPeriod = (int)Value("period", _indicatorSettings.AtrPeriod),
            },
            _ => _indicatorSettings,
        }).Normalized();
    }

    private IReadOnlyDictionary<string, PluginOutputConfig> CurrentOutputs(
        IndicatorDescriptor descriptor)
    {
        var configured = _pluginSettings.Find(descriptor.Id);
        if (configured is not null) return configured.Outputs;
        var defaults = new PluginIndicatorSettings()
            .WithPlugin(descriptor, enabled: false)
            .Find(descriptor.Id);
        return defaults?.Outputs
               ?? new Dictionary<string, PluginOutputConfig>(StringComparer.Ordinal);
    }

    private async Task EditBuiltinIndicatorAsync(string pluginId)
    {
        if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
        if (!_indicatorDescriptors.TryGetValue(pluginId, out var descriptor))
        {
            StatusText.Text = "指标 host 尚未就绪";
            return;
        }
        var result = await IndicatorConfigWindow.ShowAsync(
            this,
            descriptor,
            BuiltinEnabled(pluginId),
            BuiltinParameters(pluginId),
            CurrentOutputs(descriptor),
            allowPane: false);
        if (result is null) return;
        ApplyBuiltinParameters(pluginId, result.Parameters);
        SetBuiltinEnabled(pluginId, result.Enabled);
        PersistIndicatorVisibility();
        _pluginSettings = _pluginSettings.WithPlugin(
            descriptor,
            result.Enabled,
            result.Parameters,
            result.Outputs);
        _pluginSettingsStore.Save(_pluginSettings);
        BuildPaneMenu();
        RebuildChartScene();
        QueuePluginIndicators(force: true);
    }

    private async Task EditCustomIndicatorAsync(IndicatorDescriptor descriptor)
    {
        if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
        var config = _pluginSettings.Find(descriptor.Id);
        var result = await IndicatorConfigWindow.ShowAsync(
            this,
            descriptor,
            _customIndicatorIds.Contains(descriptor.Id),
            config?.Parameters ?? PluginIndicatorSettings.DefaultParameters(descriptor),
            CurrentOutputs(descriptor),
            allowPane: true,
            allowUninstall: true);
        if (result is null) return;
        if (result.Uninstall)
        {
            await UninstallCustomIndicatorAsync(descriptor.Id);
            return;
        }
        _pluginSettings = _pluginSettings.WithPlugin(
            descriptor,
            result.Enabled,
            result.Parameters,
            result.Outputs);
        _pluginSettingsStore.Save(_pluginSettings);
        if (result.Enabled) _customIndicatorIds.Add(descriptor.Id);
        else _customIndicatorIds.Remove(descriptor.Id);
        BuildPaneMenu();
        RebuildChartScene();
        QueuePluginIndicators(force: true);
    }

    private async Task UninstallCustomIndicatorAsync(string pluginId)
    {
        try
        {
            if (_indicatorClient is not null)
            {
                await _indicatorClient.UninstallAsync(pluginId);
            }
            _indicatorOutputs.Remove(pluginId);
            _customIndicatorIds.Remove(pluginId);
            _pluginSettings = _pluginSettings.WithoutPlugin(pluginId);
            _pluginSettingsStore.Save(_pluginSettings);
            await RestartIndicatorHostAsync();
            BuildPaneMenu();
            RebuildChartScene();
            StatusText.Text = $"已卸载插件 {pluginId}";
            AppLog.Info("Indicator", $"uninstalled plugin {pluginId}");
        }
        catch (Exception exception)
        {
            StatusText.Text = $"插件卸载失败: {exception.Message}";
            AppLog.Warn("Indicator", $"uninstall failed {pluginId}: {exception.Message}");
        }
    }

    private void LoadPluginIndicatorSettings()
    {
        _pluginSettings = _pluginSettingsStore.Load();
        _customIndicatorIds.Clear();
        foreach (var plugin in _pluginSettings.Plugins)
        {
            if (plugin.Enabled) _customIndicatorIds.Add(plugin.Id);
        }
    }

    private void SyncPluginSettingsWithDescriptors()
    {
        _pluginSettings = _pluginSettings.Normalized(_indicatorDescriptors);
        _customIndicatorIds.Clear();
        foreach (var plugin in _pluginSettings.Plugins)
        {
            if (plugin.Enabled
                && _indicatorDescriptors.TryGetValue(plugin.Id, out var descriptor)
                && !descriptor.Id.StartsWith("builtin.", StringComparison.Ordinal))
            {
                _customIndicatorIds.Add(plugin.Id);
            }
        }
        _pluginSettingsStore.Save(_pluginSettings);
    }

    private void ToggleCustomIndicator(string pluginId, bool enabled)
    {
        if (_indicatorDescriptors.TryGetValue(pluginId, out var descriptor))
        {
            var existing = _pluginSettings.Find(pluginId);
            _pluginSettings = _pluginSettings.WithPlugin(
                descriptor,
                enabled,
                existing?.Parameters);
            _pluginSettingsStore.Save(_pluginSettings);
        }
        if (enabled) _customIndicatorIds.Add(pluginId);
        else _customIndicatorIds.Remove(pluginId);
        RebuildChartScene();
        QueuePluginIndicators(force: true);
    }

    private PluginOutputConfig? FindOutputConfig(string pluginId, string outputId)
    {
        var config = _pluginSettings.Find(pluginId);
        return config is not null
               && config.Outputs.TryGetValue(outputId, out var output)
            ? output
            : null;
    }

    private ChartColor ResolveOutputColor(
        PluginOutputConfig? config,
        ChartColor fallback)
    {
        if (string.IsNullOrWhiteSpace(config?.Color)) return fallback;
        try
        {
            return ChartColor.FromHex(config.Color);
        }
        catch
        {
            return fallback;
        }
    }

    private void AddStyledSeries(
        List<ChartSeries> series,
        string pluginId,
        string outputId,
        string id,
        string pane,
        string title,
        ChartSeriesKind kind,
        double[] values,
        ChartColor fallbackColor,
        double fallbackWidth)
    {
        var config = FindOutputConfig(pluginId, outputId);
        if (config is { Visible: false }) return;
        series.Add(new ChartSeries(
            id,
            pane,
            title,
            kind,
            values,
            ResolveOutputColor(config, fallbackColor),
            config?.LineWidth ?? fallbackWidth)
        {
            LineStyle = config?.LineStyle ?? ChartLineStyle.Solid,
        });
    }

    private void AddCustomIndicatorSeries(List<ChartSeries> series, int barCount)
    {
        var ordered = _indicatorDescriptors.Values
            .Where(descriptor => _customIndicatorIds.Contains(descriptor.Id)
                                 && !descriptor.Id.StartsWith("builtin.", StringComparison.Ordinal))
            .OrderBy(descriptor => descriptor.Id, StringComparer.Ordinal);
        foreach (var descriptor in ordered)
        {
            var config = _pluginSettings.Find(descriptor.Id);
            var channel = 0;
            foreach (var output in descriptor.Outputs)
            {
                var channels = Math.Max(1, output.Channels);
                var outputConfig = config is not null
                                   && config.Outputs.TryGetValue(output.Id, out var configured)
                    ? configured
                    : null;
                var pane = string.IsNullOrWhiteSpace(outputConfig?.Pane)
                    ? output.Pane
                    : outputConfig.Pane;
                var visible = outputConfig?.Visible ?? true;
                for (var index = 0; index < channels; index++)
                {
                    var currentChannel = channel++;
                    if (!visible) continue;
                    var values = PluginOutput(descriptor.Id, currentChannel, barCount);
                    if (values is null) continue;
                    series.Add(new ChartSeries(
                        $"{descriptor.Id}:{output.Id}:{index}",
                        string.IsNullOrWhiteSpace(pane) ? "main" : pane,
                        output.Title,
                        output.Plot == IndicatorPlotKind.Histogram
                            ? ChartSeriesKind.Histogram
                            : ChartSeriesKind.Line,
                        values,
                        ResolvePluginColor(output, outputConfig?.Color, currentChannel),
                        outputConfig?.LineWidth ?? 1.1)
                    {
                        LineStyle = outputConfig?.LineStyle ?? ChartLineStyle.Solid,
                    });
                }
            }
        }
    }

    private static ChartColor ResolvePluginColor(
        IndicatorOutputDescriptor output,
        string? overrideColor,
        int index)
    {
        var text = !string.IsNullOrWhiteSpace(overrideColor)
            ? overrideColor
            : AppTheme.IsLight
                ? output.ColorLight ?? output.ColorDark
                : output.ColorDark ?? output.ColorLight;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                return ChartColor.FromHex(text);
            }
            catch
            {
                // Fall back to the palette.
            }
        }
        return (index % 4) switch
        {
            0 => AppTheme.EmaSlow,
            1 => AppTheme.EmaFast,
            2 => AppTheme.AtrLine,
            _ => AppTheme.Band,
        };
    }

    private void AddCustomIndicatorPanes(List<ChartPane> panes)
    {
        var existing = panes.Select(pane => pane.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var descriptor in _indicatorDescriptors.Values
                     .Where(descriptor => _customIndicatorIds.Contains(descriptor.Id)
                                          && !descriptor.Id.StartsWith("builtin.", StringComparison.Ordinal))
                     .OrderBy(descriptor => descriptor.Id, StringComparer.Ordinal))
        {
            var config = _pluginSettings.Find(descriptor.Id);
            foreach (var output in descriptor.Outputs)
            {
                var outputConfig = config is not null
                                   && config.Outputs.TryGetValue(output.Id, out var configured)
                    ? configured
                    : null;
                if (outputConfig is { Visible: false }) continue;
                var pane = string.IsNullOrWhiteSpace(outputConfig?.Pane)
                    ? output.Pane
                    : outputConfig.Pane;
                if (string.IsNullOrWhiteSpace(pane)
                    || string.Equals(pane, "main", StringComparison.Ordinal)
                    || !existing.Add(pane))
                {
                    continue;
                }
                panes.Add(new ChartPane(pane, descriptor.Name, ChartPaneKind.Sub, 1.2));
            }
        }
    }

    private double[]? PluginOutput(string pluginId, int channel, int barCount)
    {
        if (!_indicatorOutputs.TryGetValue(pluginId, out var channels)
            || channel < 0
            || channel >= channels.Length)
        {
            return null;
        }
        var values = channels[channel];
        return values.Length == barCount ? values : null;
    }

    private void ClearPluginOutputs() => _indicatorOutputs.Clear();

    /// <summary>
    /// 供 TQSDK_SELFTEST_INDICATOR_HOST=1 验证：host 启动、descriptor 列表、
    /// 内置 EMA 通过 IPC 计算并进入 ChartScene。
    /// </summary>
    internal async Task RunIndicatorHostSelftestAsync()
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && _indicatorDescriptors.Count == 0)
            {
                await Task.Delay(100);
            }
            QueuePluginIndicators(force: true);
            while (DateTime.UtcNow < deadline
                   && !_indicatorOutputs.ContainsKey("builtin.ema"))
            {
                await Task.Delay(100);
            }

            var result = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var bars = _bars ?? [];
                var scene = BuildScene(_symbol, _periodLabel, bars);
                var seriesIds = string.Join(",", scene.Series.Select(series => series.Id));
                var plugins = string.Join(",", _indicatorDescriptors.Keys.OrderBy(id => id));
                var ema = _indicatorOutputs.TryGetValue("builtin.ema", out var emaChannels)
                    ? emaChannels
                    : null;
                var channels = ema?.Length ?? 0;
                var emaLength = ema is { Length: > 0 } ? ema[0].Length : 0;
                return new
                {
                    ok = _indicatorDescriptors.ContainsKey("builtin.ema")
                         && channels >= 2
                         && bars.Length > 0
                         && emaLength == bars.Length
                         && scene.Series.Any(series => series.Id.StartsWith("ema", StringComparison.Ordinal)),
                    plugins,
                    channels,
                    emaLength,
                    bars = bars.Length,
                    seriesIds,
                };
            });
            WriteSelftest("indicator-host", result);
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
            {
                Dispatcher.UIThread.Post(Close);
            }
        }
        catch (Exception exception)
        {
            WriteSelftest("indicator-host", new { ok = false, error = exception.Message });
        }
    }

    private async Task ImportIndicatorSourceAsync()
    {
        if (PaneMenuButton.Flyout is Flyout flyout) flyout.Hide();
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入指标插件（F# 源码，或预编译 DLL）",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("指标插件（F# 源码 / 预编译 DLL）")
                {
                    Patterns = ["*.fs", "*.fsx", "*.dll"],
                },
            ],
        });
        var paths = files
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToArray();
        if (paths.Length == 0) return;
        await ImportIndicatorPathsAsync(paths);
    }

    /// <summary>源码编译或预编译 DLL 安装共用入口；失败原因写到状态栏和日志。</summary>
    private async Task ImportIndicatorPathsAsync(string[] paths)
    {
        var dllPaths = paths
            .Where(path => string.Equals(
                Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var sourcePaths = paths.Except(dllPaths, StringComparer.Ordinal).ToArray();
        if (dllPaths.Length > 0 && sourcePaths.Length > 0)
        {
            StatusText.Text = "不能混合选择 F# 源码和预编译 DLL";
            return;
        }
        if (dllPaths.Length > 1)
        {
            StatusText.Text = "一次只能导入一个预编译 DLL";
            return;
        }
        var installing = dllPaths.Length == 1;
        var rawId = Path.GetFileNameWithoutExtension(paths[0]);
        var pluginId = new string(rawId
            .Select(character =>
                char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'
                    ? character
                    : '_')
            .ToArray());
        if (pluginId.Length == 0) pluginId = "user.plugin";
        StatusText.Text = installing
            ? $"正在安装 {Path.GetFileName(dllPaths[0])}…"
            : sourcePaths.Length == 1
                ? $"正在编译 {Path.GetFileName(sourcePaths[0])}…"
                : $"正在编译 {sourcePaths.Length} 个源文件…";
        var hostStopped = false;
        try
        {
            // 先停 host：Windows 上旧插件 DLL 仍被宿主加载时无法清理错名残留。
            await StopIndicatorHostAsync();
            hostStopped = true;
            var result = installing
                ? await IndicatorCompilerProcess.InstallDllAsync(dllPaths[0])
                : await IndicatorCompilerProcess.CompileAndInstallAsync(sourcePaths, pluginId);
            if (!result.Success)
            {
                var detail = result.Error
                             ?? result.Diagnostics.FirstOrDefault()?.Message
                             ?? "未知错误";
                StatusText.Text = $"插件{(installing ? "安装" : "编译")}失败: {detail}";
                AppLog.Warn(
                    "Indicator",
                    $"plugin import failed ({string.Join(", ", paths)}): {detail}");
                return;
            }
            await RestartIndicatorHostAsync();
            hostStopped = false;
            var installedId = result.PluginId;
            if (installedId is not null)
            {
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < deadline
                       && !_indicatorDescriptors.ContainsKey(installedId))
                {
                    await Task.Delay(100);
                }
            }
            if (installedId is not null
                && _indicatorDescriptors.TryGetValue(installedId, out var installedDescriptor))
            {
                var existing = _pluginSettings.Find(installedId);
                var enabled = existing?.Enabled ?? true;
                _pluginSettings = _pluginSettings.WithPlugin(
                    installedDescriptor,
                    enabled,
                    existing?.Parameters);
                if (enabled) _customIndicatorIds.Add(installedId);
                else _customIndicatorIds.Remove(installedId);
                _pluginSettingsStore.Save(_pluginSettings);
                BuildPaneMenu();
                QueuePluginIndicators(force: true);
                StatusText.Text = $"已安装指标插件: {installedId}（{installedDescriptor.Name}）";
            }
            else
            {
                var errors = await LoadErrorsAsync();
                StatusText.Text = errors.Length > 0
                    ? $"插件已安装但 host 拒绝加载: {errors[0]}"
                    : "插件已安装，等待 host 加载";
                if (errors.Length > 0)
                {
                    AppLog.Warn("Indicator", string.Join(" | ", errors));
                }
            }
            AppLog.Info(
                "Indicator",
                $"plugin imported {string.Join(", ", paths)} -> {result.DllPath} "
                + $"id={result.PluginId} cached={result.Cached}");
        }
        catch (Exception exception)
        {
            StatusText.Text = $"插件导入失败: {exception.Message}";
            AppLog.Warn("Indicator", $"plugin import exception: {exception}");
        }
        finally
        {
            if (hostStopped) await RestartIndicatorHostAsync();
        }
    }

    private async Task<string[]> LoadErrorsAsync()
    {
        var client = await EnsureIndicatorHostAsync();
        if (client is null) return [];
        try
        {
            return (await client.ListDetailedAsync()).Errors;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Indicator", $"list detailed failed: {exception.Message}");
            return [];
        }
    }

    internal async Task RunIndicatorImportSelftestAsync()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), $"tqsdk-import-selftest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var sourcePath = Path.Combine(root, "import_plugin.fs");
            var pluginDirectory = Environment.GetEnvironmentVariable("TQSDK_INDICATOR_PLUGINS")
                                  ?? Path.Combine(
                                      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                      "tqsdk",
                                      "plugins",
                                      "indicators");
            await File.WriteAllTextAsync(sourcePath, """
                namespace ImportTest
                open TqSdk.Indicator.Contracts
                type ImportPlugin() =
                    let descriptor =
                        IndicatorDescriptor(
                            "test.import", "导入测试", "1.0.0", IndicatorApi.Version,
                            [| IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 20, 1, 100, 1) |],
                            [| IndicatorOutputDescriptor("value", "值", "main", IndicatorPlotKind.Line) |])
                    interface IIndicatorPlugin with
                        member _.Descriptor = descriptor
                        member _.Compute(bars, parameters, cancellationToken) =
                            cancellationToken.ThrowIfCancellationRequested()
                            [| Array.init bars.Count (fun index -> bars.[index].Close) |]
                """);
            var result = await IndicatorCompilerProcess.CompileAndInstallAsync(
                sourcePath,
                // 与真实导入一致：传文件名提示，安装 id 必须来自 Descriptor.Id。
                Path.GetFileNameWithoutExtension(sourcePath),
                new IndicatorCompilerOptions
                {
                    PluginDirectory = pluginDirectory,
                    CacheDirectory = Path.Combine(root, "cache"),
                });
            if (result.Success) await RestartIndicatorHostAsync();
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (result.Success
                   && DateTime.UtcNow < deadline
                   && !_indicatorDescriptors.ContainsKey("test.import"))
            {
                await Task.Delay(100);
            }
            if (_indicatorDescriptors.TryGetValue("test.import", out var importedDescriptor))
            {
                _pluginSettings = _pluginSettings.WithPlugin(importedDescriptor, enabled: true);
                _pluginSettingsStore.Save(_pluginSettings);
                _customIndicatorIds.Add("test.import");
                QueuePluginIndicators(force: true);
            }
            while (result.Success
                   && DateTime.UtcNow < deadline
                   && !_indicatorOutputs.ContainsKey("test.import"))
            {
                await Task.Delay(100);
            }
            var seriesIds = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scene = BuildScene(_symbol, _periodLabel, _bars ?? []);
                return string.Join(",", scene.Series.Select(series => series.Id));
            });
            WriteSelftest("indicator-import", new
            {
                ok = result.Success
                     && result.PluginId == "test.import"
                     && _indicatorDescriptors.ContainsKey("test.import")
                     && _indicatorOutputs.ContainsKey("test.import")
                     && seriesIds.Contains("test.import:value:0", StringComparison.Ordinal),
                success = result.Success,
                cached = result.Cached,
                dll = result.DllPath,
                pluginId = result.PluginId,
                plugins = string.Join(",", _indicatorDescriptors.Keys.OrderBy(id => id)),
                seriesIds,
                error = result.Error,
            });
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
            {
                Dispatcher.UIThread.Post(Close);
            }
        }
        catch (Exception exception)
        {
            WriteSelftest("indicator-import", new { ok = false, error = exception.Message });
        }
    }

    internal async Task RunIndicatorDllImportSelftestAsync()
    {
        try
        {
            var dllPath = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_IMPORT_DLL");
            var expectedId = Environment.GetEnvironmentVariable("TQSDK_SELFTEST_IMPORT_DLL_ID")
                             ?? "user.csharp-ema";
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                WriteSelftest(
                    "indicator-import-dll",
                    new { ok = false, error = $"dll not found: {dllPath}" });
                return;
            }
            await ImportIndicatorPathsAsync([dllPath]);
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline
                   && !_indicatorOutputs.ContainsKey(expectedId))
            {
                await Task.Delay(100);
            }
            var seriesIds = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scene = BuildScene(_symbol, _periodLabel, _bars ?? []);
                return string.Join(",", scene.Series.Select(series => series.Id));
            });
            WriteSelftest("indicator-import-dll", new
            {
                ok = _indicatorDescriptors.ContainsKey(expectedId)
                     && _indicatorOutputs.ContainsKey(expectedId)
                     && seriesIds.Contains(expectedId + ":ema1:0", StringComparison.Ordinal),
                pluginId = expectedId,
                plugins = string.Join(",", _indicatorDescriptors.Keys.OrderBy(id => id)),
                seriesIds,
            });
            if (Environment.GetEnvironmentVariable("TQSDK_SELFTEST_EXIT") == "1")
            {
                Dispatcher.UIThread.Post(Close);
            }
        }
        catch (Exception exception)
        {
            WriteSelftest(
                "indicator-import-dll",
                new { ok = false, error = exception.Message });
        }
    }

    private async Task RestartIndicatorHostAsync()
    {
        await StopIndicatorHostAsync();
        _indicatorHostFailureLogged = false;
        _indicatorRetryAfterUtc = DateTime.MinValue;
        await EnsureIndicatorHostAsync();
        QueuePluginIndicators(force: true);
    }

    private async Task StopIndicatorHostAsync()
    {
        IndicatorHostProcess? host;
        lock (_indicatorHostGate)
        {
            host = _indicatorHost;
            _indicatorHost = null;
            _indicatorClient = null;
            _indicatorHostTask = null;
            _indicatorDescriptors = new Dictionary<string, IndicatorDescriptor>(StringComparer.Ordinal);
        }
        if (host is not null) await host.DisposeAsync();
    }
}
