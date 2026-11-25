using TqSdk.Contracts;

namespace TqSdk.Trading.Client;

/// <summary>
/// Thread-safe client-side trading state. REST snapshots replace a collection;
/// WS diffs merge items by their server id. The UI reads snapshots on its own
/// schedule instead of binding directly to every incoming frame.
/// </summary>
public sealed class TradingBook
{
    private readonly object _gate = new();
    private AccountSnapshotDto? _account;
    private Dictionary<string, PositionSnapshotDto> _positions = new(StringComparer.Ordinal);
    private Dictionary<string, OrderSnapshotDto> _orders = new(StringComparer.Ordinal);
    private Dictionary<string, TradeSnapshotDto> _trades = new(StringComparer.Ordinal);

    public void Apply(TradingDataDto data, bool snapshot)
    {
        lock (_gate)
        {
            if (snapshot)
            {
                _account = data.Account ?? _account;
                _positions = data.Positions is null
                    ? new Dictionary<string, PositionSnapshotDto>(StringComparer.Ordinal)
                    : new Dictionary<string, PositionSnapshotDto>(data.Positions, StringComparer.Ordinal);
                _orders = data.Orders is null
                    ? new Dictionary<string, OrderSnapshotDto>(StringComparer.Ordinal)
                    : new Dictionary<string, OrderSnapshotDto>(data.Orders, StringComparer.Ordinal);
                _trades = data.Trades is null
                    ? new Dictionary<string, TradeSnapshotDto>(StringComparer.Ordinal)
                    : new Dictionary<string, TradeSnapshotDto>(data.Trades, StringComparer.Ordinal);
                return;
            }

            _account = data.Account ?? _account;
            if (data.Positions is not null)
            {
                foreach (var (id, position) in data.Positions) _positions[id] = position;
            }
            if (data.Orders is not null)
            {
                foreach (var (id, order) in data.Orders) _orders[id] = order;
            }
            if (data.Trades is not null)
            {
                foreach (var (id, trade) in data.Trades) _trades[id] = trade;
            }
        }
    }

    public TradingDataDto Snapshot()
    {
        lock (_gate)
        {
            return new TradingDataDto
            {
                Account = _account,
                Positions = new Dictionary<string, PositionSnapshotDto>(_positions, StringComparer.Ordinal),
                Orders = new Dictionary<string, OrderSnapshotDto>(_orders, StringComparer.Ordinal),
                Trades = new Dictionary<string, TradeSnapshotDto>(_trades, StringComparer.Ordinal),
            };
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _account = null;
            _positions.Clear();
            _orders.Clear();
            _trades.Clear();
        }
    }
}
