import type { AccountSnapshot, PositionSnapshot, Quote } from "../api/client";
import { finite } from "./format";
import { positionMultiplier, positionOpenPrice } from "./positionMath";

export function liveFloatProfit(
  positions: Record<string, PositionSnapshot>,
  quotes: Record<string, Quote>,
): number {
  let total = 0;
  for (const row of Object.values(positions)) {
    const quote = quotes[row.instrument_id];
    const last = finite(quote?.last_price) ? quote.last_price : row.last_price;
    const long = row.volume_long ?? 0;
    const short = row.volume_short ?? 0;
    const multiplier = positionMultiplier(row, quote);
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
    if (finite(last) && (long === 0 || finite(longOpen)) && (short === 0 || finite(shortOpen))) {
      total += finite(longOpen) ? (last - longOpen) * long * multiplier : 0;
      total += finite(shortOpen) ? (shortOpen - last) * short * multiplier : 0;
    } else {
      total +=
        (row.float_profit_long ?? 0) + (row.float_profit_short ?? 0) ||
        (row.position_profit_long ?? 0) + (row.position_profit_short ?? 0) ||
        row.float_profit ||
        row.position_profit ||
        0;
    }
  }
  return total;
}

/** Replaces the server float P&L/equity with quote-level marks when positions exist. */
export function displayAccount(
  account: AccountSnapshot | undefined,
  positions: Record<string, PositionSnapshot>,
  quotes: Record<string, Quote>,
): AccountSnapshot | undefined {
  if (!account) return account;
  if (Object.keys(positions).length === 0) return account;
  const floatProfit = liveFloatProfit(positions, quotes);
  const equity =
    finite(account.balance) && finite(account.float_profit)
      ? account.balance - account.float_profit + floatProfit
      : account.balance;
  return { ...account, balance: equity, float_profit: floatProfit };
}
