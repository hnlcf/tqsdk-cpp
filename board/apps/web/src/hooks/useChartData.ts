import {
  createEffect,
  createMemo,
  createSignal,
  untrack,
  type Accessor,
} from "solid-js";
import {
  getKline,
  getQuote,
  type KlineAdjust,
  type KlineBar,
  type Quote,
} from "../api/client";
import type { OHLCV } from "../indicators/indicators";
import { mergeBars, toOHLCV } from "../chart/data";

interface Options {
  symbol: Accessor<string>;
  duration: Accessor<number>;
  adjust: Accessor<KlineAdjust>;
  enabled?: Accessor<boolean>;
  onQuote: (symbol: string, quote: Quote) => void;
  onError: (message: string) => void;
}

interface VariantMeta {
  hasMore: boolean;
  oldestNs?: number;
}

type HistoryMeta = Record<KlineAdjust, VariantMeta>;

const INITIAL_PAGE_SIZE = 200;
const OLDER_PAGE_SIZE = 300;
const LIVE_BARS_LIMIT = 2_000;

function emptyMeta(): HistoryMeta {
  return {
    none: { hasMore: false },
    forward: { hasMore: false },
    back: { hasMore: false },
  };
}

function pageMeta(
  response: {
    bars: KlineBar[];
    has_more?: boolean;
    next_before?: number;
  },
  allowMore: boolean,
): VariantMeta {
  const first = response.bars[0]?.datetime;
  return {
    hasMore: allowMore && (response.has_more ?? response.bars.length >= INITIAL_PAGE_SIZE),
    oldestNs: response.next_before ?? first,
  };
}

/**
 * Owns chart history/live-bar merge and the request-generation guard used when
 * the selected symbol or period changes while a REST request is in flight.
 *
 * Drag-to-history is raw-only: adjusted main-continuous pages need a series-wide
 * roll factor and cannot be safely adjusted page by page. The initial adjusted
 * window remains fully supported.
 */
export function useChartData(options: Options) {
  const [historyVariants, setHistoryVariants] = createSignal<Record<KlineAdjust, OHLCV[]>>({
    none: [],
    forward: [],
    back: [],
  });
  const [liveBars, setLiveBars] = createSignal<OHLCV[]>([]);
  const [historyMeta, setHistoryMeta] = createSignal<HistoryMeta>(emptyMeta());
  const [loadingOlder, setLoadingOlder] = createSignal(false);
  let generation = 0;

  async function load(symbol: string, duration: number) {
    const current = ++generation;
    setHistoryVariants({ none: [], forward: [], back: [] });
    setHistoryMeta(emptyMeta());
    setLiveBars([]);
    setLoadingOlder(false);
    try {
      const [quote, raw] = await Promise.all([
        getQuote(symbol),
        getKline(symbol, duration, "none", undefined, { limit: INITIAL_PAGE_SIZE }),
      ]);
      const variants: Record<KlineAdjust, OHLCV[]> = {
        none: toOHLCV(raw.bars),
        forward: [],
        back: [],
      };
      const meta = emptyMeta();
      meta.none = pageMeta(raw, true);
      // 主连 1d 才有换月复权；一次性取回原始/前复权/后复权，切换时不发请求。
      // 复权模式暂不支持跨页拖动，但首屏窗口仍完整返回。
      if (symbol.startsWith("KQ.m@") && duration === 86_400_000_000_000) {
        const [forward, back] = await Promise.all([
          getKline(symbol, duration, "forward", undefined, { limit: INITIAL_PAGE_SIZE }),
          getKline(symbol, duration, "back", undefined, { limit: INITIAL_PAGE_SIZE }),
        ]);
        variants.forward = forward.adjusted ? toOHLCV(forward.bars) : variants.none;
        variants.back = back.adjusted ? toOHLCV(back.bars) : variants.none;
        meta.forward = pageMeta(forward, false);
        meta.back = pageMeta(back, false);
      }
      if (current !== generation) return;
      options.onQuote(symbol, quote);
      setHistoryVariants(variants);
      setHistoryMeta(meta);
    } catch (error) {
      if (current !== generation) return;
      options.onError(error instanceof Error ? error.message : String(error));
    }
  }

  /**
   * Load one older raw page. ChartPanel calls this from the time-scale
   * overscroll region; duplicate/in-flight calls are ignored here, and a
   * generation check discards pages if the symbol/period changed meanwhile.
   */
  async function loadOlder(): Promise<void> {
    if (loadingOlder()) return;
    if (options.adjust() !== "none") return;
    const current = generation;
    const meta = historyMeta().none;
    if (!meta.hasMore || !meta.oldestNs) return;

    const symbol = options.symbol();
    const duration = options.duration();
    const before = meta.oldestNs;
    setLoadingOlder(true);
    try {
      const response = await getKline(symbol, duration, "none", undefined, {
        before,
        limit: OLDER_PAGE_SIZE,
      });
      if (current !== generation) return;
      const incoming = toOHLCV(response.bars ?? []);
      if (incoming.length === 0) {
        setHistoryMeta((previous) => ({
          ...previous,
          none: { ...previous.none, hasMore: false },
        }));
        return;
      }
      setHistoryVariants((previous) => ({
        ...previous,
        none: mergeBars(previous.none, incoming, Number.POSITIVE_INFINITY),
      }));

      const nextBefore = response.next_before ?? incoming[0].time * 1_000_000_000;
      const progressed = typeof nextBefore === "number" && nextBefore < before;
      setHistoryMeta((previous) => ({
        ...previous,
        none: {
          hasMore: progressed && (response.has_more ?? incoming.length >= OLDER_PAGE_SIZE),
          oldestNs: progressed ? nextBefore : undefined,
        },
      }));
    } catch (error) {
      if (current !== generation) return;
      // 出错后停止本轮自动续拉，避免用户停在最左端时持续重试。
      setHistoryMeta((previous) => ({
        ...previous,
        none: { ...previous.none, hasMore: false },
      }));
      options.onError(error instanceof Error ? error.message : String(error));
    } finally {
      if (current === generation) setLoadingOlder(false);
    }
  }

  function applyKline(symbol: string, duration: string, payload: unknown) {
    if (options.adjust() !== "none") return;
    if (symbol !== options.symbol() || Number(duration) !== options.duration()) return;
    const update = payload as { reset?: boolean; bars?: KlineBar[] };
    const incoming = toOHLCV(update.bars ?? []);
    if (incoming.length === 0) return;
    if (update.reset) {
      setLiveBars(incoming.slice(-LIVE_BARS_LIMIT));
    } else {
      setLiveBars((previous) => mergeBars(previous, incoming, LIVE_BARS_LIMIT));
    }
  }

  createEffect(() => {
    if (options.enabled && !options.enabled()) return;
    const symbol = options.symbol();
    const duration = options.duration();
    untrack(() => {
      void load(symbol, duration);
    });
  });

  const chartBars = createMemo(() => {
    const history = historyVariants()[options.adjust()] ?? historyVariants().none;
    if (options.adjust() !== "none") return history;
    return liveBars().length > 0
      ? mergeBars(history, liveBars(), Number.POSITIVE_INFINITY)
      : history;
  });

  const hasOlderHistory = () =>
    options.adjust() === "none" && historyMeta().none.hasMore;

  return {
    chartBars,
    applyKline,
    loadOlder,
    loadingOlder,
    hasOlderHistory,
  };
}
