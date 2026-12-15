import type {
  AccountSnapshot,
  OrderSnapshot,
  PositionSnapshot,
  TradeData,
  TradeSnapshot,
} from "../api/client";

export interface TradingState {
  account?: AccountSnapshot;
  positions: Record<string, PositionSnapshot>;
  orders: Record<string, OrderSnapshot>;
  trades: Record<string, TradeSnapshot>;
}

function mergeEntityDiff<T>(
  previous: Record<string, T>,
  incoming: Record<string, T> | undefined,
): Record<string, T> {
  if (!incoming) return previous;
  const merged = { ...previous };
  for (const [id, value] of Object.entries(incoming)) {
    // Node WS entity_diff reports removed entries as null.
    if (value === null || value === undefined) {
      delete merged[id];
    } else {
      merged[id] = value;
    }
  }
  return merged;
}

/** Snapshot replaces; diff merges by id/symbol. */
export function mergeTradeData(
  previous: TradingState,
  incoming: TradeData,
  snapshot: boolean,
): TradingState {
  const account = incoming.account ?? previous.account;
  if (snapshot) {
    // A quote-only snapshot must not wipe the trading tables. Only a key that
    // is actually present in the snapshot replaces that entity map.
    const has = (key: keyof TradeData) => Object.prototype.hasOwnProperty.call(incoming, key);
    return {
      account,
      positions: has("positions") ? (incoming.positions ?? {}) : previous.positions,
      orders: has("orders") ? (incoming.orders ?? {}) : previous.orders,
      trades: has("trades") ? (incoming.trades ?? {}) : previous.trades,
    };
  }
  return {
    account,
    positions: mergeEntityDiff(previous.positions, incoming.positions),
    orders: mergeEntityDiff(previous.orders, incoming.orders),
    trades: mergeEntityDiff(previous.trades, incoming.trades),
  };
}
