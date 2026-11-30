using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TqSdk.Contracts;
using TqSdk.MarketData.Client;
using TqSdk.Table;
using TqSdk.Trading.Client;
using TqSdk.Ui;

namespace TqSdk.Desktop;

internal sealed record RuntimePositionRow(
    string Key,
    string Account,
    string Instrument,
    long VolumeLong,
    long VolumeShort,
    double? Margin,
    double? FloatProfit);

/// <summary>
/// 运行状态窗口：对齐 Web Ops 页，展示 readyz、网关进程指标、Tick/K 线缓存、
/// 账户截面和跨账户组合持仓。打开期间每 3 秒刷新一次。
/// </summary>
internal sealed class RuntimeStatusWindow : Window
{
    private readonly TqSdkRestClient _rest;
    private readonly TqSdkTradingClient _trading;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly TextBlock _updated = new()
    {
        Foreground = AppTheme.Muted,
        FontSize = UiTokens.Fonts.Caption,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Border _errorBorder;
    private readonly TextBlock _error = new()
    {
        Foreground = AppTheme.Up,
        TextWrapping = TextWrapping.Wrap,
        FontSize = UiTokens.Fonts.Caption,
    };
    private readonly TextBlock _readyValue;
    private readonly TextBlock _readyDetail;
    private readonly TextBlock _processValue;
    private readonly TextBlock _processDetail;
    private readonly TextBlock _tickValue;
    private readonly TextBlock _tickDetail;
    private readonly TextBlock _klineValue;
    private readonly TextBlock _klineDetail;
    private readonly StackPanel _accounts = new() { Spacing = 6 };
    private readonly TextBlock _portfolioTotals = new()
    {
        Foreground = AppTheme.Text,
        FontSize = UiTokens.Fonts.Label,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TradingTableView<RuntimePositionRow> _positions;
    private bool _refreshing;
    private bool _closed;

    private RuntimeStatusWindow(TqSdkRestClient rest, TqSdkTradingClient trading)
    {
        _rest = rest;
        _trading = trading;
        Title = "运行状态";
        Width = 1_120;
        Height = 780;
        MinWidth = 900;
        MinHeight = 600;
        Background = AppTheme.Background;
        FontFamily = AppTheme.UiFontFamily;
        FontSize = UiTokens.Fonts.Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _errorBorder = new Border
        {
            Background = AppTheme.UpFaint,
            BorderBrush = AppTheme.Up,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6),
            IsVisible = false,
            Child = _error,
        };
        var readyCard = CreateCard("网关", out _readyValue, out _readyDetail);
        var processCard = CreateCard("网关进程", out _processValue, out _processDetail);
        var tickCard = CreateCard("Tick 缓存", out _tickValue, out _tickDetail);
        var klineCard = CreateCard("K 线缓存", out _klineValue, out _klineDetail);
        var cards = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
        };
        readyCard.Margin = new Thickness(0, 0, 6, 6);
        processCard.Margin = new Thickness(6, 0, 0, 6);
        tickCard.Margin = new Thickness(0, 6, 6, 0);
        klineCard.Margin = new Thickness(6, 6, 0, 0);
        Grid.SetColumn(processCard, 1);
        Grid.SetRow(tickCard, 1);
        Grid.SetRow(klineCard, 1);
        Grid.SetColumn(klineCard, 1);
        cards.Children.Add(readyCard);
        cards.Children.Add(processCard);
        cards.Children.Add(tickCard);
        cards.Children.Add(klineCard);

        _positions = new TradingTableView<RuntimePositionRow>(
            "runtime-portfolio-positions",
            new TableColumn<RuntimePositionRow>[]
            {
                new() { Key = "account", Header = "账户", Width = 110, Value = row => row.Account },
                new() { Key = "instrument", Header = "合约", Width = 150, Value = row => row.Instrument },
                new()
                {
                    Key = "long", Header = "多", Width = 70,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.VolumeLong, Format = "N0",
                    Foreground = row => row.VolumeLong > 0 ? AppTheme.Up : AppTheme.Muted,
                },
                new()
                {
                    Key = "short", Header = "空", Width = 70,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.VolumeShort, Format = "N0",
                    Foreground = row => row.VolumeShort > 0 ? AppTheme.Down : AppTheme.Muted,
                },
                new()
                {
                    Key = "margin", Header = "保证金", Width = 120,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.Margin ?? double.NaN, Format = "N2",
                },
                new()
                {
                    Key = "float", Header = "浮盈", Width = 120,
                    Alignment = HorizontalAlignment.Right,
                    Value = row => row.FloatProfit ?? double.NaN, Format = "N2",
                    Foreground = row => row.FloatProfit > 0 ? AppTheme.Up
                        : row.FloatProfit < 0 ? AppTheme.Down : AppTheme.Muted,
                },
            },
            rowKey: row => row.Key,
            theme: AppTheme.TableTheme);
        _positions.SetEmptyText("暂无跨账户持仓");
        _positions.Height = 220;

        var content = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(12, 6, 12, 12),
        };
        content.Children.Add(_errorBorder);
        content.Children.Add(cards);
        content.Children.Add(Section("账户", _accounts));
        var portfolio = new StackPanel { Spacing = 8 };
        portfolio.Children.Add(_portfolioTotals);
        portfolio.Children.Add(_positions);
        content.Children.Add(Section("组合账户", portfolio));
        content.Children.Add(new TextBlock
        {
            Text = "端点  /readyz  /accounts  /tick-cache/status  /kline-cache/status  /metrics  /portfolio",
            Foreground = AppTheme.Subtle,
            FontSize = UiTokens.Fonts.Caption,
            TextWrapping = TextWrapping.Wrap,
        });

        var refresh = new Button
        {
            Content = "刷新",
            Height = 26,
            Padding = new Thickness(12, 0),
            FontSize = UiTokens.Fonts.Label,
        };
        refresh.Click += async (_, _) => await RefreshAsync();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock
        {
            Text = "运行状态",
            Foreground = AppTheme.Text,
            FontSize = UiTokens.Fonts.Title,
            FontWeight = FontWeight.SemiBold,
        });
        title.Children.Add(new TextBlock
        {
            Text = "TRADING / READY / STORAGE · 每 3 秒刷新",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
        });
        header.Children.Add(title);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(_updated);
        actions.Children.Add(refresh);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var headerBorder = new Border
        {
            Background = AppTheme.Surface,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 10),
            Child = header,
        };
        root.Children.Add(headerBorder);
        var scroll = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;

        Opened += async (_, _) =>
        {
            _timer.Tick += OnTimerTick;
            _timer.Start();
            await RefreshAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        };
    }

    public static Task ShowAsync(
        Window owner,
        TqSdkRestClient rest,
        TqSdkTradingClient trading) =>
        new RuntimeStatusWindow(rest, trading).ShowDialog(owner);

    private async void OnTimerTick(object? sender, EventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_refreshing || _closed) return;
        _refreshing = true;
        var errors = new List<string>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            JsonElement? ready = null;
            JsonElement? metrics = null;
            JsonElement? tickCache = null;
            JsonElement? klineCache = null;
            AccountsResponseDto? accounts = null;
            PortfolioResponseDto? portfolio = null;
            try { ready = await _rest.GetReadyzAsync(cts.Token); }
            catch (Exception exception) { errors.Add("readyz: " + exception.Message); }
            try { metrics = await _rest.GetMetricsAsync(cts.Token); }
            catch (Exception exception) { errors.Add("metrics: " + exception.Message); }
            try { tickCache = await _rest.GetTickCacheStatusAsync(cts.Token); }
            catch (Exception exception) { errors.Add("tick-cache: " + exception.Message); }
            try { klineCache = await _rest.GetKlineCacheStatusAsync(cts.Token); }
            catch (Exception exception) { errors.Add("kline-cache: " + exception.Message); }
            try { accounts = await _trading.GetAccountsAsync(cts.Token); }
            catch (Exception exception) { errors.Add("accounts: " + exception.Message); }
            try { portfolio = await _trading.GetPortfolioAsync(cts.Token); }
            catch (Exception exception) { errors.Add("portfolio: " + exception.Message); }

            ApplyReady(ready);
            ApplyMetrics(metrics);
            ApplyCache(tickCache, _tickValue, _tickDetail, "Tick");
            ApplyCache(klineCache, _klineValue, _klineDetail, "K线");
            ApplyAccounts(accounts);
            ApplyPortfolio(portfolio);
            _updated.Text = $"更新 {DateTime.Now:HH:mm:ss}";
            _error.Text = string.Join(" | ", errors.Distinct(StringComparer.Ordinal));
            _errorBorder.IsVisible = errors.Count > 0;
        }
        catch (Exception exception)
        {
            _error.Text = exception.Message;
            _errorBorder.IsVisible = true;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ApplyReady(JsonElement? ready)
    {
        if (ready is not { } root)
        {
            _readyValue.Text = "--";
            _readyDetail.Text = "无法连接 node";
            _readyValue.Foreground = AppTheme.Muted;
            return;
        }
        var isReady = Bool(root, "ready");
        _readyValue.Text = isReady ? "READY" : "NOT READY";
        _readyValue.Foreground = isReady ? AppTheme.Down : AppTheme.Gold;
        var mdConnected = Bool(root, "md", "connected");
        var tdPhase = Text(root, "td", "phase") ?? "unknown";
        var expected = Bool(root, "td", "expected_disconnect");
        _readyDetail.Text = $"MD {(mdConnected ? "connected" : "offline")} · TD {tdPhase} · "
                            + $"expected disconnect {expected}";
    }

    private void ApplyMetrics(JsonElement? metrics)
    {
        if (metrics is not { } root)
        {
            _processValue.Text = "--";
            _processDetail.Text = "无法连接 node";
            _processValue.Foreground = AppTheme.Muted;
            return;
        }
        var gateway = Child(root, "gateway", "process");
        _processValue.Text = gateway is null ? "WAITING" : "ONLINE";
        _processValue.Foreground = gateway is null ? AppTheme.Gold : AppTheme.Down;
        if (gateway is not { } process)
        {
            _processDetail.Text = "gateway.process 不可用";
            return;
        }
        var pid = Number(process, "pid");
        var uptimeMs = Number(process, "uptime_ms");
        var auth = Number(process, "auth.requests");
        var connects = Number(process, "md.connects");
        var reconnects = Number(process, "md.reconnects");
        var mdErrors = Number(process, "md.errors");
        _processDetail.Text =
            $"pid {Count(pid)} · uptime {Duration(uptimeMs)}\n"
            + $"auth {Count(auth)} · md connects {Count(connects)}\n"
            + $"md reconnect {Count(reconnects)} · md errors {Count(mdErrors)}";
    }

    private static void ApplyCache(
        JsonElement? cache,
        TextBlock value,
        TextBlock detail,
        string label)
    {
        if (cache is not { } root)
        {
            value.Text = "--";
            detail.Text = "无法连接 node";
            value.Foreground = AppTheme.Muted;
            return;
        }
        var enabled = Bool(root, "enabled");
        var ready = Bool(root, "ready");
        value.Text = !enabled ? "DISABLED" : ready ? "ONLINE" : "DEGRADED";
        value.Foreground = !enabled ? AppTheme.Muted : ready ? AppTheme.Down : AppTheme.Gold;
        var file = Text(root, "file") ?? "-";
        var accepted = Count(Number(root, "accepted"));
        var written = Count(Number(root, "written"));
        var pending = Count(Number(root, "pending"));
        var dropped = Count(Number(root, "dropped"));
        detail.Text = $"{label} accepted {accepted} · written {written}\n"
                      + $"pending {pending} · dropped {dropped}\n{file}";
    }

    private void ApplyAccounts(AccountsResponseDto? accounts)
    {
        _accounts.Children.Clear();
        if (accounts is null)
        {
            _accounts.Children.Add(new TextBlock
            {
                Text = "账户截面不可用",
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
            });
            return;
        }
        if (accounts.Accounts.Count == 0)
        {
            _accounts.Children.Add(new TextBlock
            {
                Text = "暂无账户",
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
            });
            return;
        }
        foreach (var item in accounts.Accounts)
        {
            var snapshot = item.Account;
            var risk = snapshot?.RiskRatio;
            var title = $"{item.AccountId}"
                        + (string.IsNullOrWhiteSpace(item.Label) || item.Label == item.AccountId
                            ? ""
                            : $" · {item.Label}")
                        + (item.Primary || item.AccountId == accounts.Default ? "  DEFAULT" : "")
                        + (item.Ready ? "  READY" : "  NOT READY");
            var panel = new StackPanel { Spacing = 2 };
            panel.Children.Add(new TextBlock
            {
                Text = title,
                Foreground = item.Ready ? AppTheme.Down : AppTheme.Gold,
                FontSize = UiTokens.Fonts.Label,
                FontWeight = AppTheme.UiFontWeight,
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"权益 {Money(snapshot?.Balance)} · 可用 {Money(snapshot?.Available)} · "
                       + $"保证金 {Money(snapshot?.Margin)} · 风险度 "
                       + (risk is { } ratio ? $"{ratio * 100:F2}%" : "--"),
                Foreground = AppTheme.Muted,
                FontSize = UiTokens.Fonts.Caption,
                TextWrapping = TextWrapping.Wrap,
            });
            _accounts.Children.Add(new Border
            {
                Background = AppTheme.PanelAlt,
                BorderBrush = AppTheme.Border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6),
                Child = panel,
            });
        }
    }

    private void ApplyPortfolio(PortfolioResponseDto? portfolio)
    {
        if (portfolio is null)
        {
            _portfolioTotals.Text = "组合账户不可用";
            _positions.SetRows([]);
            return;
        }
        var totals = portfolio.Totals;
        _portfolioTotals.Text =
            $"总权益 {Money(totals.Balance)} · 总可用 {Money(totals.Available)} · "
            + $"总保证金 {Money(totals.Margin)} · 总浮盈 {Money(totals.FloatProfit)}";
        _positions.SetRows(portfolio.Positions
            .Select((position, index) => new RuntimePositionRow(
                $"{position.AccountId}-{position.InstrumentId}-{index}",
                string.IsNullOrWhiteSpace(position.AccountId) ? "--" : position.AccountId!,
                position.InstrumentId,
                position.VolumeLong ?? 0,
                position.VolumeShort ?? 0,
                position.Margin,
                position.FloatProfit))
            .ToArray());
    }

    private static Border Section(string title, Control content)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = AppTheme.Text,
            FontSize = UiTokens.Fonts.Section,
            FontWeight = FontWeight.SemiBold,
        });
        panel.Children.Add(content);
        return new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Child = panel,
        };
    }

    private static Border CreateCard(
        string title,
        out TextBlock value,
        out TextBlock detail)
    {
        value = new TextBlock
        {
            Text = "--",
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Title,
            FontWeight = FontWeight.SemiBold,
        };
        detail = new TextBlock
        {
            Foreground = AppTheme.Muted,
            FontSize = UiTokens.Fonts.Caption,
            TextWrapping = TextWrapping.Wrap,
        };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = AppTheme.Subtle,
            FontSize = UiTokens.Fonts.Caption,
        });
        panel.Children.Add(value);
        panel.Children.Add(detail);
        return new Border
        {
            Background = AppTheme.Panel,
            BorderBrush = AppTheme.Border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10),
            Child = panel,
        };
    }

    private static JsonElement? Child(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object
                || !current.TryGetProperty(name, out current))
            {
                return null;
            }
        }
        return current;
    }

    private static bool Bool(JsonElement root, params string[] path) =>
        Child(root, path) is { ValueKind: JsonValueKind.True };

    private static string? Text(JsonElement root, params string[] path) =>
        Child(root, path) is { ValueKind: JsonValueKind.String } element
            ? element.GetString()
            : null;

    private static double? Number(JsonElement root, params string[] path) =>
        Child(root, path) is { ValueKind: JsonValueKind.Number } element
        && element.TryGetDouble(out var value)
            ? value
            : null;

    private static string Money(double? value) =>
        value is { } number && double.IsFinite(number) ? number.ToString("N2") : "--";

    private static string Count(double? value) =>
        value is { } number && double.IsFinite(number) ? number.ToString("N0") : "--";

    private static string Duration(double? milliseconds)
    {
        if (milliseconds is not { } ms || !double.IsFinite(ms) || ms < 0) return "--";
        var span = TimeSpan.FromMilliseconds(ms);
        return span.TotalDays >= 1
            ? $"{(int)span.TotalDays}d {span.Hours}h"
            : span.TotalHours >= 1
                ? $"{(int)span.TotalHours}h {span.Minutes}m"
                : $"{(int)span.TotalMinutes}m {span.Seconds}s";
    }
}
