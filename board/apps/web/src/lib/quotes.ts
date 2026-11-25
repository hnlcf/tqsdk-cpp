import type { Quote } from "../api/client";

type QuoteFields = Record<string, unknown>;

/**
 * WS quote frames are field-level diffs: only keys whose value changed are
 * present. The symbol map is only the transport grouping, so merging the map
 * with `{ ...previous, ...next }` would replace a full quote with the sparse
 * diff. Merge inside each quote instead and keep the last known value when a
 * nullable field is explicitly reported as unavailable.
 */
export function mergeQuote(previous: Quote | undefined, incoming: Quote): Quote {
  if (!previous) return { ...incoming };
  const merged = { ...previous, ...incoming } as Quote;
  const previousFields = previous as unknown as QuoteFields;
  const mergedFields = merged as unknown as QuoteFields;
  for (const [key, value] of Object.entries(incoming as unknown as QuoteFields)) {
    if (value === null && previousFields[key] !== null && previousFields[key] !== undefined) {
      mergedFields[key] = previousFields[key];
    }
  }
  return merged;
}

/** Merge a `{symbol: field-diff}` frame into the existing symbol map. */
export function mergeQuoteMap(
  previous: Record<string, Quote>,
  incoming: Record<string, Quote>,
): Record<string, Quote> {
  const next = { ...previous };
  for (const [symbol, quote] of Object.entries(incoming)) {
    next[symbol] = mergeQuote(previous[symbol], quote);
  }
  return next;
}
