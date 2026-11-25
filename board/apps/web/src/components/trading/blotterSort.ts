import type { OrderSnapshot, TradeSnapshot } from "../../api/client";
import type {
  OrderSort,
  OrderSortKey,
  SortDirection,
  TradeSort,
  TradeSortKey,
} from "../../lib/tablePreferences";
import { DIRECTION_LABEL, OFFSET_LABEL } from "./labels";

const ORDER_NUMERIC_KEYS = new Set<OrderSortKey>([
  "insert_date_time",
  "limit_price",
  "volume_orign",
  "volume_left",
]);

const TRADE_NUMERIC_KEYS = new Set<TradeSortKey>([
  "trade_date_time",
  "price",
  "volume",
]);

export function defaultOrderSortDirection(id: OrderSortKey): SortDirection {
  return ORDER_NUMERIC_KEYS.has(id) ? "desc" : "asc";
}

export function defaultTradeSortDirection(id: TradeSortKey): SortDirection {
  return TRADE_NUMERIC_KEYS.has(id) ? "desc" : "asc";
}

export function orderStatusText(row: OrderSnapshot): string {
  return row.last_msg || row.status || (row.is_dead ? "FINISHED" : "ALIVE");
}

function orderValue(row: OrderSnapshot, key: OrderSortKey): string | number | null {
  switch (key) {
    case "insert_date_time":
      return row.insert_date_time ?? null;
    case "order_id":
      return row.order_id;
    case "instrument_id":
      return row.instrument_id;
    case "direction":
      return DIRECTION_LABEL[row.direction ?? ""] ?? row.direction ?? null;
    case "offset":
      return OFFSET_LABEL[row.offset ?? ""] ?? row.offset ?? null;
    case "limit_price":
      return row.limit_price ?? null;
    case "volume_orign":
      return row.volume_orign ?? null;
    case "volume_left":
      return row.volume_left ?? null;
    case "status":
      return orderStatusText(row);
  }
}

function tradeValue(row: TradeSnapshot, key: TradeSortKey): string | number | null {
  switch (key) {
    case "trade_date_time":
      return row.trade_date_time ?? null;
    case "trade_id":
      return row.trade_id;
    case "instrument_id":
      return row.instrument_id;
    case "direction":
      return DIRECTION_LABEL[row.direction ?? ""] ?? row.direction ?? null;
    case "offset":
      return OFFSET_LABEL[row.offset ?? ""] ?? row.offset ?? null;
    case "price":
      return row.price ?? null;
    case "volume":
      return row.volume ?? null;
  }
}

function compareValues(
  left: string | number | null,
  right: string | number | null,
  direction: SortDirection,
): number {
  if (left === null && right === null) return 0;
  if (left === null) return 1;
  if (right === null) return -1;
  let result =
    typeof left === "string" || typeof right === "string"
      ? String(left).localeCompare(String(right), "zh-CN")
      : left - right;
  if (direction === "desc") result = -result;
  return result;
}

/** Sorts without mutating props.orders; null values stay at the bottom. */
export function sortOrderRows(rows: OrderSnapshot[], sort: OrderSort): OrderSnapshot[] {
  return [...rows].sort((left, right) => {
    const result = compareValues(
      orderValue(left, sort.id),
      orderValue(right, sort.id),
      sort.direction,
    );
    return result || left.order_id.localeCompare(right.order_id);
  });
}

/** Sorts without mutating props.trades; null values stay at the bottom. */
export function sortTradeRows(rows: TradeSnapshot[], sort: TradeSort): TradeSnapshot[] {
  return [...rows].sort((left, right) => {
    const result = compareValues(
      tradeValue(left, sort.id),
      tradeValue(right, sort.id),
      sort.direction,
    );
    return result || left.trade_id.localeCompare(right.trade_id);
  });
}
