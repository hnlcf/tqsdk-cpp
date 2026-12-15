import type { PositionSnapshot, Quote } from "../api/types";
import { finite } from "./format";
import { fallbackVolumeMultiple } from "./instruments";

/** Resolve contract multiplier from position, quote, then built-in product table. */
export function positionMultiplier(
  row: PositionSnapshot,
  quote?: Quote,
  symbol = row.instrument_id,
): number {
  if (finite(row.volume_multiple) && row.volume_multiple > 0) return row.volume_multiple;
  if (finite(quote?.volume_multiple) && quote.volume_multiple > 0) {
    return quote.volume_multiple;
  }
  return fallbackVolumeMultiple(symbol) || 1;
}

/**
 * Prefer CTP/TQ total open cost to derive the per-unit average open price;
 * fall back to an explicit open/position price when cost is unavailable.
 */
export function positionOpenPrice(
  volume: number,
  openCost: number | null | undefined,
  explicitPrice: number | null | undefined,
  multiplier: number,
): number | null {
  if (volume > 0 && finite(openCost) && openCost > 0 && multiplier > 0) {
    return openCost / (volume * multiplier);
  }
  if (finite(explicitPrice) && explicitPrice > 0) return explicitPrice;
  return null;
}
