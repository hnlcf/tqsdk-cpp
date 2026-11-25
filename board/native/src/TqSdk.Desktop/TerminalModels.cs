using System.Collections.ObjectModel;

namespace TqSdk.Desktop;

public sealed class TerminalViewModel
{
    public ObservableCollection<PositionRow> Positions { get; } = [];
    public ObservableCollection<OrderRow> Orders { get; } = [];
    public ObservableCollection<TradeRow> Trades { get; } = [];
}

public sealed record WatchItem(string Symbol, string Name);

public sealed record PositionRow(
    string Symbol,
    string Direction,
    long Volume,
    double OpenPrice,
    double LastPrice,
    double Margin,
    double FloatProfit);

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
    bool IsDead);

public sealed record TradeRow(
    string TradeId,
    string TimeText,
    string Symbol,
    string Direction,
    string Offset,
    double Price,
    long Volume);
