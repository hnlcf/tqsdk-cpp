import type { PositionSnapshot } from "../api/client";
import { finite, formatMoney, formatPrice } from "./format";

export interface ChartPositionLine {
  id: "long" | "short";
  side: "LONG" | "SHORT";
  price: number;
  volume: number;
  pnl?: number;
  label: string;
}

interface Options {
  position?: PositionSnapshot;
  /** Quote last price, falling back to the latest chart bar close. */
  markPrice?: number;
  volumeMultiple?: number;
  decimals?: number;
}

function signedMoney(value: number | undefined): string {
  if (value === undefined) return "—";
  const sign = value >= 0 ? "+" : "-";
  return `${sign}${formatMoney(Math.abs(value))}`;
}

function leg(
  id: "long" | "short",
  volume: number | undefined,
  openPrice: number | null | undefined,
  markPrice: number | undefined,
  volumeMultiple: number,
  decimals: number,
): ChartPositionLine | undefined {
  const qty = Math.max(0, Math.floor(volume ?? 0));
  if (qty <= 0 || !finite(openPrice) || openPrice <= 0) return undefined;
  const pnl =
    finite(markPrice) && volumeMultiple > 0
      ? id === "long"
        ? (markPrice - openPrice) * qty * volumeMultiple
        : (openPrice - markPrice) * qty * volumeMultiple
      : undefined;
  const side = id === "long" ? "多" : "空";
  return {
    id,
    side: id === "long" ? "LONG" : "SHORT",
    price: openPrice,
    volume: qty,
    pnl,
    label: `${side} ${qty}手 @${formatPrice(openPrice, decimals)} 浮盈 ${signedMoney(pnl)}`,
  };
}

/**
 * Builds the long/short cost-basis lines for the chart. The calculation is
 * intentionally the same as the position table: open_price_* is preferred,
 * position_price_* is the fallback, and the mark is the latest quote.
 */
export function buildPositionLines(options: Options): ChartPositionLine[] {
  const position = options.position;
  if (!position) return [];
  const decimals = Math.max(0, Math.min(6, options.decimals ?? 2));
  const multiplier =
    (finite(position.volume_multiple) && position.volume_multiple > 0
      ? position.volume_multiple
      : finite(options.volumeMultiple) && options.volumeMultiple > 0
        ? options.volumeMultiple
        : 1) || 1;
  const markPrice =
    finite(options.markPrice) && options.markPrice > 0 ? options.markPrice : undefined;

  return [
    leg(
      "long",
      position.volume_long,
      position.open_price_long ?? position.position_price_long,
      markPrice,
      multiplier,
      decimals,
    ),
    leg(
      "short",
      position.volume_short,
      position.open_price_short ?? position.position_price_short,
      markPrice,
      multiplier,
      decimals,
    ),
  ].filter((line): line is ChartPositionLine => line !== undefined);
}
