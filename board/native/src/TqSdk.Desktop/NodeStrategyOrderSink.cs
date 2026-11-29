using TqSdk.Contracts;
using TqSdk.Strategy.Trading;
using TqSdk.Trading.Client;

namespace TqSdk.Desktop;

/// <summary>
/// 策略实盘/模拟执行适配器：策略层只看到 IStrategyOrderSink，node 仍负责账户权限、
/// 风控、交易所规则和回报。连续合约/指数合约不直接报单。
/// </summary>
internal sealed class NodeStrategyOrderSink(
    TqSdkTradingClient trading,
    TqSdk.MarketData.CatalogRepository? catalog) : IStrategyOrderSink
{
    public async Task<long> GetNetPositionAsync(
        string accountId,
        string symbol,
        CancellationToken cancellationToken = default)
    {
        var positions = await trading.GetPositionsAsync(accountId, cancellationToken)
            .ConfigureAwait(false);
        if (!positions.TryGetValue(symbol, out var position)) return 0;
        return (position.VolumeLong ?? 0) - (position.VolumeShort ?? 0);
    }

    public async Task<string?> PlaceOrderAsync(
        string accountId,
        StrategyOrderRequest order,
        CancellationToken cancellationToken = default)
    {
        if (order.Symbol.StartsWith("KQ.", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "策略执行必须使用实际合约；连续/指数合约不能直接报单");
        }
        if (order.Volume <= 0) throw new InvalidOperationException("order volume must be positive");
        var instrument = catalog?.Find(order.Symbol);
        var response = await trading.InsertOrderAsync(
            new InsertOrderRequestDto
            {
                InstrumentId = order.Symbol,
                ExchangeId = instrument?.ExchangeId,
                Direction = order.Direction,
                Offset = order.Offset,
                PriceType = "LIMIT",
                LimitPrice = order.LimitPrice,
                TimeCond = "GFD",
                VolumeCond = "ANY",
                Volume = order.Volume,
            },
            accountId,
            cancellationToken).ConfigureAwait(false);
        if (response.Success != true)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(response.Error) ? "node rejected order" : response.Error);
        }
        return string.IsNullOrWhiteSpace(response.OrderId)
            ? throw new InvalidOperationException("node 未返回 order_id")
            : response.OrderId;
    }

    public async Task CancelAllAsync(
        string accountId,
        string symbol,
        CancellationToken cancellationToken = default)
    {
        var orders = await trading.GetOrdersAsync(accountId, cancellationToken).ConfigureAwait(false);
        foreach (var order in orders.Values.Where(order =>
                     string.Equals(order.InstrumentId, symbol, StringComparison.Ordinal)
                     && IsActive(order.Status)))
        {
            var response = await trading.CancelOrderAsync(
                order.OrderId, accountId, cancellationToken).ConfigureAwait(false);
            if (response.Success != true)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(response.Error)
                        ? $"cancel {order.OrderId} rejected"
                        : response.Error);
            }
        }
    }

    private static bool IsActive(string? status) =>
        !string.IsNullOrWhiteSpace(status)
        && status is not ("FINISHED" or "CANCELLED" or "REJECTED" or "ALLTRADED"
            or "已撤" or "全部成交" or "已拒绝");
}
