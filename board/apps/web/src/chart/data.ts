import type { KlineBar } from "../api/client";
import type { OHLCV } from "../indicators/indicators";

/** Convert API klines (ns timestamps) to chart seconds, dropping invalid rows. */
export function toOHLCV(rows: KlineBar[]): OHLCV[] {
  return rows
    .filter((row) => Number.isFinite(row.datetime) && row.datetime > 0)
    .map((row) => ({
      time: Math.floor(row.datetime / 1_000_000_000),
      open: row.open,
      high: row.high,
      low: row.low,
      close: row.close,
      volume: row.volume,
    }))
    .sort((a, b) => a.time - b.time);
}

/**
 * Merge bars by time (incoming wins). `maxBars` only bounds the live tail;
 * history pagination passes Infinity so dragging left is not truncated.
 */
export function mergeBars(
  previous: OHLCV[],
  incoming: OHLCV[],
  maxBars = Number.POSITIVE_INFINITY,
): OHLCV[] {
  const map = new Map<number, OHLCV>();
  for (const bar of previous) map.set(bar.time, bar);
  for (const bar of incoming) map.set(bar.time, bar);
  const merged = [...map.values()].sort((a, b) => a.time - b.time);
  if (!Number.isFinite(maxBars) || maxBars <= 0 || merged.length <= maxBars) {
    return merged;
  }
  return merged.slice(-Math.floor(maxBars));
}
