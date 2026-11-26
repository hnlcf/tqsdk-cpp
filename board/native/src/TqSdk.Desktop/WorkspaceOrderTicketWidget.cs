using Avalonia;
using TqSdk.Ui;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using TqSdk.Contracts;

namespace TqSdk.Desktop;

internal sealed class WorkspaceOrderTicketWidget : UserControl
{
    private readonly WorkspaceContext _context;
    private readonly TextBlock _symbol;
    private readonly TextBlock _account;
    private readonly TextBlock _position;
    private readonly TextBlock _message;
    private readonly TextBox _price;
    private readonly TextBox _volume;
    private readonly ComboBox _priceType;
    private readonly ComboBox _advanced;
    private readonly ComboBox _closeOffset;
    private readonly Button _buy;
    private readonly Button _sell;
    private readonly Button _close;
    private bool _priceTouched;
    private string? _lastSymbol;
    private string _sideHint = "";

    public WorkspaceOrderTicketWidget(WorkspaceContext context)
    {
        _context = context;
        _symbol = new TextBlock
        {
            FontFamily = AppTheme.UiFontFamily,
            FontSize = UiTokens.Fonts.Body,
            Foreground = WorkspaceText.Accent,
        };
        _account = new TextBlock { FontSize = UiTokens.Fonts.Label, Foreground = WorkspaceText.Muted };
        _position = new TextBlock { FontSize = UiTokens.Fonts.Label, Foreground = WorkspaceText.Muted };
        _message = new TextBlock
        {
            FontSize = UiTokens.Fonts.Label,
            Foreground = WorkspaceText.Muted,
            TextWrapping = TextWrapping.Wrap,
        };
        _price = new TextBox { FontFamily = AppTheme.UiFontFamily, FontSize = UiTokens.Fonts.Body, Height = 28 };
        _price.TextChanged += (_, _) => _priceTouched = true;
        _volume = new TextBox { Text = "1", FontSize = UiTokens.Fonts.Body, Height = 28 };
        _priceType = new ComboBox
        {
            ItemsSource = new[] { "限价", "对价", "市价", "五档价" },
            SelectedIndex = 1,
            Height = 28,
            FontSize = UiTokens.Fonts.Body,
        };
        _advanced = new ComboBox
        {
            ItemsSource = new[] { "普通", "FAK", "FOK" },
            SelectedIndex = 0,
            Height = 28,
            FontSize = UiTokens.Fonts.Body,
        };
        _closeOffset = new ComboBox
        {
            ItemsSource = new[] { "平仓", "平今", "平昨" },
            SelectedIndex = 0,
            Height = 28,
            FontSize = UiTokens.Fonts.Label,
        };
        ToolTip.SetTip(_closeOffset, "平仓方式：平仓 / 平今 / 平昨");
        _buy = MakeButton("买开", AppTheme.Up, AppTheme.OnAccent);
        _sell = MakeButton("卖开", AppTheme.Down, AppTheme.OnAccent);
        _close = MakeButton("平仓", AppTheme.Button, AppTheme.Text);
        _buy.Click += async (_, _) => await SubmitAsync("BUY", "OPEN");
        _sell.Click += async (_, _) => await SubmitAsync("SELL", "OPEN");
        _close.Click += async (_, _) =>
        {
            var position = _context.PositionProvider();
            var direction = (position?.VolumeLong ?? 0) >= (position?.VolumeShort ?? 0)
                ? "SELL"
                : "BUY";
            var offset = _closeOffset.SelectedIndex switch
            {
                1 => "CLOSETODAY",
                2 => "CLOSEYESTERDAY",
                _ => "CLOSE",
            };
            await SubmitAsync(direction, offset);
        };
        var decrement = new Button { Content = "−", Width = 28, Height = 28 };
        var increment = new Button { Content = "+", Width = 28, Height = 28 };
        decrement.Click += (_, _) => StepPrice(-1);
        increment.Click += (_, _) => StepPrice(1);
        var priceRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,28,4,28"),
            Children = { _price, decrement, increment },
        };
        Grid.SetColumn(decrement, 2);
        Grid.SetColumn(increment, 4);
        var typeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,78,4,84"),
            Children = { _priceType, _advanced, _closeOffset },
        };
        Grid.SetColumn(_advanced, 2);
        Grid.SetColumn(_closeOffset, 4);
        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,5,*,5,*"),
            Children = { _buy, _sell, _close },
        };
        var preflight = new Button
        {
            Content = "预检",
            Height = 24,
            FontSize = UiTokens.Fonts.Caption,
            Padding = new Thickness(6, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        preflight.Click += async (_, _) =>
        {
            if (!TryBuildRequest("BUY", "OPEN", out var request, out var error))
            {
                _message.Text = error;
                return;
            }
            preflight.IsEnabled = false;
            try
            {
                var result = await _context.PreflightOrder(request);
                _message.Text = result.Ok
                    ? $"预检通过：保证金 {WorkspaceText.Money(result.Margin)}，可开 {result.MaxVolume ?? 0} 手"
                    : result.Error ?? "预检失败";
            }
            catch (Exception exception)
            {
                _message.Text = exception.Message;
            }
            finally
            {
                preflight.IsEnabled = true;
            }
        };
        var algo = new Button
        {
            Content = "算法",
            Height = 24,
            FontSize = UiTokens.Fonts.Caption,
            Padding = new Thickness(4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        ToolTip.SetTip(algo, "冰山 / 增强冰山 / TWAP 算法下单");
        algo.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var initialVolume = long.TryParse(_volume.Text, out var parsed) ? parsed : 1;
            var request = await AlgoOrderDialog.ShowAsync(owner, _context.SymbolProvider(), initialVolume);
            if (request is null) return;
            algo.IsEnabled = false;
            _message.Text = "提交算法任务...";
            try
            {
                var result = await _context.SubmitAlgo(request);
                _message.Text = result.Message;
            }
            catch (Exception exception)
            {
                _message.Text = exception.Message;
            }
            finally
            {
                algo.IsEnabled = true;
            }
        };
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,40,4,48"),
            Children = { _message, algo, preflight },
        };
        Grid.SetColumn(algo, 2);
        Grid.SetColumn(preflight, 4);
        Grid.SetColumn(_sell, 2);
        Grid.SetColumn(_close, 4);
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(8, 5),
                Spacing = 4,
                Children =
                {
                    _symbol,
                    _account,
                    _position,
                    typeRow,
                    priceRow,
                    _volume,
                    buttons,
                    footer,
                },
            },
        };
    }

    public void Update()
    {
        var symbol = _context.SymbolProvider();
        var quote = _context.QuoteProvider();
        var account = _context.AccountProvider();
        var position = _context.PositionProvider();
        _symbol.Text = symbol;
        _account.Text = $"可用 {WorkspaceText.Money(account?.Available)}";
        _position.Text =
            $"可平  多 {position?.VolumeLong ?? 0} / 空 {position?.VolumeShort ?? 0}"
            + (_sideHint.Length > 0 ? $"   盘口带入 {_sideHint}" : "");
        if (!_priceTouched || symbol != _lastSymbol)
        {
            _price.Text = quote?.LastPrice is > 0
                ? quote.LastPrice.Value.ToString("F" + Math.Clamp(quote.PriceDecs ?? 1, 0, 4))
                : _price.Text;
            _priceTouched = false;
        }
        _lastSymbol = symbol;
    }

    public void SetPrice(double price, string side)
    {
        _price.Text = price.ToString("F" + Math.Clamp(_context.QuoteProvider()?.PriceDecs ?? 1, 0, 4));
        _priceTouched = true;
        _sideHint = side == "BUY" ? "买入价" : "卖出价";
    }

    private void StepPrice(int direction)
    {
        var tick = _context.QuoteProvider()?.PriceTick is > 0
            ? _context.QuoteProvider()!.PriceTick!.Value
            : 1;
        if (!double.TryParse(_price.Text, out var current)) current = 0;
        var next = Math.Max(tick, current + direction * tick);
        _price.Text = next.ToString("F" + Math.Clamp(_context.QuoteProvider()?.PriceDecs ?? 1, 0, 4));
    }

    private async Task SubmitAsync(string direction, string offset)
    {
        if (!TryBuildRequest(direction, offset, out var request, out var error))
        {
            _message.Text = error;
            return;
        }
        SetBusy(true);
        _message.Text = "提交中...";
        try
        {
            var result = await _context.SubmitOrder(request);
            _message.Text = result.Message;
        }
        catch (Exception exception)
        {
            _message.Text = exception.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private bool TryBuildRequest(
        string direction,
        string offset,
        out InsertOrderRequestDto request,
        out string error)
    {
        request = new InsertOrderRequestDto();
        error = "";
        var quote = _context.QuoteProvider();
        var position = _context.PositionProvider();
        var priceType = _priceType.SelectedIndex switch
        {
            1 => "BEST",
            2 => "ANY",
            3 => "FIVELEVEL",
            _ => "LIMIT",
        };
        var advanced = _advanced.SelectedIndex switch
        {
            1 => "FAK",
            2 => "FOK",
            _ => "NONE",
        };
        if (!double.TryParse(_price.Text, out var price) || price < 0)
        {
            error = "请输入有效价格";
            return false;
        }
        if (!long.TryParse(_volume.Text, out var volume) || volume <= 0)
        {
            error = "请输入有效手数";
            return false;
        }
        if (priceType == "LIMIT" && price <= 0)
        {
            error = "限价单必须填写价格";
            return false;
        }
        if (priceType == "BEST")
        {
            price = direction == "BUY" ? quote?.AskPrice1 ?? price : quote?.BidPrice1 ?? price;
        }
        if (offset is "CLOSE" or "CLOSETODAY" or "CLOSEYESTERDAY")
        {
            var available = direction == "SELL"
                ? offset switch
                {
                    "CLOSETODAY" => position?.VolumeLongToday ?? 0,
                    "CLOSEYESTERDAY" => position?.VolumeLongHis ?? 0,
                    _ => position?.VolumeLong ?? 0,
                }
                : offset switch
                {
                    "CLOSETODAY" => position?.VolumeShortToday ?? 0,
                    "CLOSEYESTERDAY" => position?.VolumeShortHis ?? 0,
                    _ => position?.VolumeShort ?? 0,
                };
            if (available <= 0)
            {
                error = direction == "SELL" ? "没有可平的多头仓位" : "没有可平的空头仓位";
                return false;
            }
            if (volume > available)
            {
                error = $"可平数量最多 {available} 手";
                return false;
            }
        }
        request = new InsertOrderRequestDto
        {
            InstrumentId = _context.SymbolProvider(),
            Direction = direction,
            Offset = offset,
            PriceType = priceType,
            Advanced = advanced,
            LimitPrice = priceType is "ANY" or "FIVELEVEL" ? 0 : price,
            TimeCond = "GFD",
            VolumeCond = "ANY",
            Volume = volume,
        };
        return true;
    }

    private void SetBusy(bool busy)
    {
        _buy.IsEnabled = !busy;
        _sell.IsEnabled = !busy;
        _close.IsEnabled = !busy;
    }

    private static Button MakeButton(string text, IBrush background, IBrush foreground) => new()
    {
        Content = text,
        Height = 30,
        Padding = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        Background = background,
        Foreground = foreground,
        FontSize = UiTokens.Fonts.Body,
        FontWeight = FontWeight.SemiBold,
    };
}
