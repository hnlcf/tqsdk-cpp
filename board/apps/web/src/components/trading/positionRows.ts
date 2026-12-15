import type { AccountSnapshot, PositionSnapshot, Quote } from "../../api/client";
import { finite, priceDecimals } from "../../lib/format";
import { instrumentName } from "../../lib/instruments";
import { positionMultiplier, positionOpenPrice } from "../../lib/positionMath";
import type { PositionColumnId, PositionSort, SortDirection } from "../../lib/tablePreferences";

export type { PositionSort } from "../../lib/tablePreferences";

export interface PositionRow {
  symbol: string;
  name: string;
  direction: string;
  total: number;
  openAverage: number | null;
  lastPrice: number | null;
  margin: number;
  profit: number;
  profitRatio: number | null;
  marketValue: number | null;
  capitalRatio: number | null;
  decimals: number;
}

export type PositionSortKey = PositionColumnId;
export type PositionSortDirection = SortDirection;

const NUMERIC_SORT_KEYS = new Set<PositionSortKey>([
  "total",
  "openAverage",
  "lastPrice",
  "margin",
  "profit",
  "profitRatio",
  "marketValue",
  "capitalRatio",
]);

/** First click on a numeric column should show the largest values first. */
export function defaultPositionSortDirection(id: PositionSortKey): PositionSortDirection {
  return NUMERIC_SORT_KEYS.has(id) ? "desc" : "asc";
}

/**
 * Sorts a position snapshot without mutating the caller. Null prices/P&L are
 * always placed at the bottom; equal values fall back to symbol order so live
 * quote updates cannot make rows swap places randomly.
 */
export function sortPositionRows(rows: PositionRow[], sort: PositionSort): PositionRow[] {
  return [...rows].sort((left, right) => {
    const a = left[sort.id];
    const b = right[sort.id];
    if (a === null && b === null) return left.symbol.localeCompare(right.symbol);
    if (a === null) return 1;
    if (b === null) return -1;
    let result =
      typeof a === "string" || typeof b === "string"
        ? String(a).localeCompare(String(b), "zh-CN")
        : a - b;
    if (sort.direction === "desc") result = -result;
    return result || left.symbol.localeCompare(right.symbol);
  });
}

function weightedOpen(
  longVolume: number,
  shortVolume: number,
  longPrice: number | null | undefined,
  shortPrice: number | null | undefined,
): number | null {
  const parts: Array<{ volume: number; price: number }> = [];
  if (longVolume > 0 && finite(longPrice)) parts.push({ volume: longVolume, price: longPrice });
  if (shortVolume > 0 && finite(shortPrice)) parts.push({ volume: shortVolume, price: shortPrice });
  if (parts.length === 0) return null;
  const volume = parts.reduce((sum, part) => sum + part.volume, 0);
  return parts.reduce((sum, part) => sum + part.price * part.volume, 0) / volume;
}

/**
 * One row per contract: long/short are merged into total volume and one
 * weighted open price. Latest price and P&L are recomputed from live quotes
 * so the table does not wait for a new CTP position query.
 */
export function buildPositionRows(
  positions: Record<string, PositionSnapshot>,
  quotes: Record<string, Quote>,
  account: AccountSnapshot | undefined,
): PositionRow[] {
  return Object.values(positions)
    .map((row) => {
      const symbol = row.instrument_id;
      const quote = quotes[symbol];
      const long = row.volume_long ?? 0;
      const short = row.volume_short ?? 0;
      const total = long + short;
      if (total <= 0) return null;

      const decimals = finite(row.price_decs)
        ? Math.max(0, Math.min(6, row.price_decs))
        : priceDecimals(quote, 2);
      const lastPrice = finite(quote?.last_price)
        ? quote.last_price
        : finite(row.last_price)
          ? row.last_price
          : null;
      const multiplier = positionMultiplier(row, quote, symbol);
      const longOpen = positionOpenPrice(
        long,
        row.open_cost_long,
        row.open_price_long ?? row.position_price_long,
        multiplier,
      );
      const shortOpen = positionOpenPrice(
        short,
        row.open_cost_short,
        row.open_price_short ?? row.position_price_short,
        multiplier,
      );
      const openAverage = weightedOpen(long, short, longOpen, shortOpen);

      const canRecompute =
        lastPrice !== null &&
        (long === 0 || finite(longOpen)) &&
        (short === 0 || finite(shortOpen));
      const longProfit = finite(longOpen) ? (lastPrice! - longOpen) * long * multiplier : 0;
      const shortProfit = finite(shortOpen) ? (shortOpen - lastPrice!) * short * multiplier : 0;
      const storedProfit =
        (row.float_profit_long ?? 0) + (row.float_profit_short ?? 0) ||
        (row.position_profit_long ?? 0) + (row.position_profit_short ?? 0) ||
        row.float_profit ||
        row.position_profit ||
        0;
      const profit = canRecompute ? longProfit + shortProfit : storedProfit;
      const margin = row.margin ?? (row.margin_long ?? 0) + (row.margin_short ?? 0);
      const marketValue = lastPrice === null ? null : total * lastPrice * multiplier;
      const capitalRatio =
        account?.balance && account.balance > 0 ? margin / account.balance : null;
      const profitRatio = margin > 0 ? profit / margin : null;

      return {
        symbol,
        name: row.instrument_name || quote?.instrument_name || instrumentName(symbol),
        direction: long > 0 && short > 0 ? "双向" : long > 0 ? "多" : "空",
        total,
        openAverage,
        lastPrice,
        margin,
        profit,
        profitRatio,
        marketValue,
        capitalRatio,
        decimals,
      };
    })
    .filter((row): row is PositionRow => row !== null)
    .sort((a, b) => a.symbol.localeCompare(b.symbol));
}
