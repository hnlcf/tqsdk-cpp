using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using TqSdk.MarketData.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 主终端和工作区共享的只读行模型。RefreshBlotters 从 TradingBook snapshot
/// 重新生成记录；表格按内容去重，不把网络事件直接绑定到 ObservableCollection。
/// </summary>
public sealed class TerminalViewModel
{
    public ObservableCollection<PositionRow> Positions { get; } = [];
    public ObservableCollection<OrderRow> Orders { get; } = [];
    public ObservableCollection<TradeRow> Trades { get; } = [];
}

/// <summary>
/// 主窗口/工作区共享的自选行。Name 可更新；Last/Change/Tone 由 UI 定时器
/// 从 QuoteBook 采样，通过 INotifyPropertyChanged 驱动价格列刷新。
/// </summary>
public sealed class WatchItem : INotifyPropertyChanged
{
    private string _name;
    private string _last = "--";
    private string _delta = "";
    private string _change = "";
    private string _volume = "";
    private string _openInterest = "";
    private string _oiChange = "";
    private IBrush _tone = AppTheme.Muted;

    public WatchItem(string symbol, string name)
    {
        Symbol = symbol;
        _name = name;
    }

    public string Symbol { get; }
    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }
    public string Last { get => _last; private set => Set(ref _last, value); }
    public string Delta { get => _delta; private set => Set(ref _delta, value); }
    public string Change { get => _change; private set => Set(ref _change, value); }
    public string Volume { get => _volume; private set => Set(ref _volume, value); }
    public string OpenInterest { get => _openInterest; private set => Set(ref _openInterest, value); }
    public string OiChange { get => _oiChange; private set => Set(ref _oiChange, value); }
    public IBrush Tone { get => _tone; private set => Set(ref _tone, value); }

    public void Update(QuoteSnapshot? quote)
    {
        if (quote?.LastPrice is not > 0)
        {
            Last = "--";
            Delta = "";
            Change = "";
            Volume = "";
            OpenInterest = "";
            OiChange = "";
            Tone = AppTheme.Muted;
            return;
        }
        var decimals = Math.Clamp(quote.PriceDecs ?? 1, 0, 4);
        Last = quote.LastPrice.Value.ToString("F" + decimals);
        Volume = quote.Volume is > 0 ? quote.Volume.Value.ToString("N0") : "--";
        OpenInterest = quote.OpenInterest is > 0 ? quote.OpenInterest.Value.ToString("N0") : "--";
        OiChange = quote.OpenInterest is > 0 && quote.PreOpenInterest is > 0
            ? (quote.OpenInterest.Value - quote.PreOpenInterest.Value).ToString("+0;-0;0")
            : "--";
        var previous = quote.PreSettlement ?? quote.PreClose;
        if (previous is > 0)
        {
            var delta = quote.LastPrice.Value - previous.Value;
            Delta = delta.ToString($"+0.{new string('0', decimals)};-0.{new string('0', decimals)};0");
            Change = $"{delta / previous.Value * 100:+0.00;-0.00;0.00}%";
            Tone = delta switch
            {
                > 0 => AppTheme.Up,
                < 0 => AppTheme.Down,
                _ => AppTheme.Muted,
            };
        }
        else
        {
            Delta = "";
            Change = "";
            Tone = AppTheme.Text;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed record PositionRow(
    string Symbol,
    string Direction,
    long Volume,
    long TodayVolume,
    long HisVolume,
    double OpenPrice,
    double LastPrice,
    double Margin,
    double FloatProfit,
    double PositionProfit);

public sealed record OrderRow(
    string OrderId,
    string TimeText,
    string Symbol,
    string Direction,
    string Offset,
    double Price,
    long Volume,
    long VolumeLeft,
    string Status,
    string PriceType,
    string LastMsg,
    bool IsDead,
    bool IsError);

public sealed record TradeRow(
    string TradeId,
    string OrderId,
    string TimeText,
    string Symbol,
    string Direction,
    string Offset,
    double Price,
    long Volume,
    double Commission);
