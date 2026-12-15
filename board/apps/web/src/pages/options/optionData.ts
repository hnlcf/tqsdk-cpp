import type {
  InstrumentMeta,
  KlineBar,
  OptionAnalytics,
  OptionAnalyticsRow,
  OptionChain,
  OptionChainItem,
  OptionSurface,
  OptionSurfaceRow,
  Quote,
} from "../../api/client";
import type { PayoffLeg } from "../../components/PayoffChart";
import type { Bar } from "../../data/mock";

export interface OptionChainRow {
  strike: number;
  call?: OptionChainItem;
  put?: OptionChainItem;
}

export interface SurfaceRow extends OptionSurfaceRow {
  expire: number;
  expiryTime: number;
  atmStrike?: number;
}

export function toBars(bars: KlineBar[]): Bar[] {
  return bars
    .filter((bar) => Number.isFinite(bar.datetime) && bar.datetime > 0)
    .map((bar) => ({
      time: Math.floor(bar.datetime / 1_000_000_000),
      open: bar.open,
      high: bar.high,
      low: bar.low,
      close: bar.close,
      volume: bar.volume,
    }));
}

const OPTION_LIVE_BAR_LIMIT = 2_000;

export function mergeOptionBars(
  previous: Bar[],
  incoming: Bar[],
  reset = false,
  limit = OPTION_LIVE_BAR_LIMIT,
): Bar[] {
  if (incoming.length === 0) return previous;
  if (reset) return incoming.slice(-limit);
  const byTime = new Map<number, Bar>();
  for (const bar of previous) byTime.set(bar.time, bar);
  for (const bar of incoming) byTime.set(bar.time, bar);
  return [...byTime.values()].sort((left, right) => left.time - right.time).slice(-limit);
}

export function priceOf(
  quote: Quote | undefined,
  instrument: InstrumentMeta | undefined,
): number {
  const value = quote?.last_price;
  if (typeof value === "number" && Number.isFinite(value) && value > 0) {
    return value;
  }
  return instrument?.last_price ?? 0;
}

/**
 * Underlying spot fallback for pre-open / non-trading hours when TQ returns
 * "-" for last_price. Prefer last_price, then previous settlement/close, then
 * catalog last_price.
 */
export function spotPriceOf(
  quote: Quote | undefined,
  instrument: InstrumentMeta | undefined,
): number {
  const last = quote?.last_price;
  if (typeof last === "number" && Number.isFinite(last) && last > 0) {
    return last;
  }
  for (const candidate of [quote?.pre_settlement, quote?.pre_close]) {
    if (typeof candidate === "number" && Number.isFinite(candidate) && candidate > 0) {
      return candidate;
    }
  }
  const fallback = instrument?.last_price;
  return typeof fallback === "number" && Number.isFinite(fallback) && fallback > 0
    ? fallback
    : 0;
}

export function buildChainRows(chain: OptionChain | undefined): OptionChainRow[] {
  const calls = new Map<number, OptionChainItem>();
  const puts = new Map<number, OptionChainItem>();
  for (const item of chain?.calls ?? []) calls.set(item.strike_price, item);
  for (const item of chain?.puts ?? []) puts.set(item.strike_price, item);
  return [...new Set([...calls.keys(), ...puts.keys()])]
    .sort((a, b) => a - b)
    .map((strike) => ({ strike, call: calls.get(strike), put: puts.get(strike) }));
}

export function findAtmStrike(
  chain: OptionChain | undefined,
  analytics: OptionAnalytics | undefined,
): number | undefined {
  const fromAnalytics = analytics?.atm_strike;
  if (typeof fromAnalytics === "number") return fromAnalytics;
  const spot = spotPriceOf(chain?.underlying_quote, chain?.underlying_contract);
  if (!spot) return undefined;
  let best: number | undefined;
  for (const row of buildChainRows(chain)) {
    if (best === undefined || Math.abs(row.strike - spot) < Math.abs(best - spot)) {
      best = row.strike;
    }
  }
  return best;
}

export function indexAnalytics(
  analytics: OptionAnalytics | undefined,
): Map<string, OptionAnalyticsRow> {
  const map = new Map<string, OptionAnalyticsRow>();
  for (const row of analytics?.rows ?? []) map.set(row.instrument_id, row);
  return map;
}

export function atmImpliedVolatility(analytics: OptionAnalytics | undefined): number | undefined {
  const atm = analytics?.atm_strike;
  if (atm === undefined) return undefined;
  const row = (analytics?.rows ?? []).find(
    (item) => item.strike === atm && item.implied_volatility !== null,
  );
  return row?.implied_volatility ?? analytics?.vol;
}

export function buildPayoffLegs(options: {
  selected: OptionChainItem[];
  analyticsBySymbol: Map<string, OptionAnalyticsRow>;
  quoteOf: (item?: OptionChainItem) => Quote | undefined;
  fallbackIv: number | undefined;
}): PayoffLeg[] {
  return options.selected.map((item) => {
    const analyticsRow = options.analyticsBySymbol.get(item.instrument_id);
    return {
      id: item.instrument_id,
      instrumentId: item.instrument_id,
      optionClass: item.option_class === "PUT" ? "PUT" : "CALL",
      strike: item.strike_price,
      premium: priceOf(options.quoteOf(item), item),
      multiplier: item.volume_multiple || 1,
      iv: analyticsRow?.implied_volatility ?? options.fallbackIv ?? 0.2,
    };
  });
}

export function averageLegIv(legs: PayoffLeg[], fallbackIv: number | undefined): number {
  const values = legs
    .map((leg) => leg.iv)
    .filter((value) => Number.isFinite(value) && value > 0);
  if (values.length === 0) return fallbackIv ?? 0.2;
  return values.reduce((sum, value) => sum + value, 0) / values.length;
}

export function daysToExpiry(chain: OptionChain | undefined, now = Date.now()): number {
  const expiry = chain?.expire_datetime;
  if (!expiry) return 30;
  const days = (expiry * 1000 - now) / 86_400_000;
  return Number.isFinite(days) ? Math.max(0, days) : 30;
}

export function payoffKey(
  chain: OptionChain | undefined,
  underlying: string,
  selected: OptionChainItem[],
): string {
  return `${chain?.underlying ?? underlying}|${chain?.expire_datetime ?? 0}|${selected
    .map((item) => item.instrument_id)
    .sort()
    .join(",")}`;
}

export function buildSurfaceRows(surface: OptionSurface | undefined): SurfaceRow[] {
  return (
    (surface?.expiries ?? [])
      .flatMap((expiry) =>
        expiry.rows.map((row) => ({
          ...row,
          expire: expiry.expire_datetime,
          expiryTime: expiry.time_to_expiry,
          atmStrike: expiry.atm_strike,
        })),
      )
  );
}

export function initialOptionFocus(
  chain: OptionChain,
  remembered?: string,
): OptionChainItem | undefined {
  const restored = remembered
    ? [...chain.calls, ...chain.puts].find((item) => item.instrument_id === remembered)
    : undefined;
  if (restored) return restored;
  const spot = spotPriceOf(chain.underlying_quote, chain.underlying_contract);
  let initialFocus = chain.calls[0] ?? chain.puts[0];
  if (spot > 0) {
    for (const item of chain.calls) {
      if (
        !initialFocus ||
        Math.abs(item.strike_price - spot) < Math.abs(initialFocus.strike_price - spot)
      ) {
        initialFocus = item;
      }
    }
  }
  return initialFocus;
}

export function quoteSeedForChain(target: string, chain: OptionChain): Record<string, Quote> {
  const seed: Record<string, Quote> = { [target]: chain.underlying_quote };
  for (const item of [...chain.calls, ...chain.puts]) seed[item.instrument_id] = item.quote;
  return seed;
}
