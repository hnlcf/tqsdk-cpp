import { decodeMessagePack } from "./msgpack";
import { WS_ENCODING, wsUrl } from "./http";
import type { KlineSubscription, MarketHandlers, MarketStream, Quote } from "./client";

export function createMarketStream(
  handlers: MarketHandlers,
  account?: string,
  encoding: "json" | "msgpack" = WS_ENCODING,
): MarketStream {
  let socket: WebSocket | undefined;
  let retry = 0;
  let closed = false;
  let online = false;
  let reconnectTimer: number | undefined;
  let pingTimer: number | undefined;
  const symbols = new Set<string>();
  const klines = new Map<string, KlineSubscription>();
  const topics = new Set<string>();
  let pendingQuotes: Record<string, Quote> = {};
  let quoteFrame: number | undefined;

  const klineKey = (kline: KlineSubscription) => `${kline.symbol}|${kline.duration_ns}`;
  const flushQuotes = () => {
    quoteFrame = undefined;
    const quotes = pendingQuotes;
    pendingQuotes = {};
    if (Object.keys(quotes).length > 0) handlers.onQuote?.(quotes);
  };
  const queueQuotes = (quotes: Record<string, Quote>) => {
    // Several diffs can arrive inside one animation frame. Merge fields per
    // symbol instead of letting the last sparse diff replace earlier ones.
    for (const [symbol, quote] of Object.entries(quotes)) {
      const pending = pendingQuotes[symbol];
      pendingQuotes[symbol] = pending ? { ...pending, ...quote } : quote;
    }
    if (quoteFrame !== undefined) return;
    if (typeof window.requestAnimationFrame === "function") {
      quoteFrame = window.requestAnimationFrame(flushQuotes);
    } else {
      quoteFrame = window.setTimeout(flushQuotes, 0);
    }
  };
  const send = (payload: Record<string, unknown>) => {
    if (socket?.readyState === WebSocket.OPEN) {
      socket.send(JSON.stringify(payload));
    }
  };
  const sendSubscribe = () => {
    send({
      op: "subscribe",
      symbols: [...symbols],
      klines: [...klines.values()],
      topics: [...topics],
    });
  };
  const applyKlineMap = (nextKlines: unknown) => {
    if (!nextKlines || typeof nextKlines !== "object") return;
    for (const [symbol, byDuration] of Object.entries(nextKlines as object)) {
      if (!byDuration || typeof byDuration !== "object") continue;
      for (const [duration, payload] of Object.entries(byDuration as object)) {
        handlers.onKline?.(symbol, duration, payload);
      }
    }
  };

  const connect = () => {
    if (closed) return;
    handlers.onStatus?.("connecting");
    socket = new WebSocket(wsUrl(account, encoding));
    socket.binaryType = "arraybuffer";
    socket.onmessage = (event) => {
      let message: Record<string, unknown>;
      try {
        if (typeof event.data === "string") {
          message = JSON.parse(event.data) as Record<string, unknown>;
        } else {
          message = decodeMessagePack(new Uint8Array(event.data as ArrayBuffer)) as Record<
            string,
            unknown
          >;
        }
      } catch {
        return;
      }
      const data = message.data as Record<string, any> | undefined;
      switch (message.type) {
        case "welcome":
          online = true;
          retry = 0;
          handlers.onStatus?.("online");
          sendSubscribe();
          window.clearInterval(pingTimer);
          pingTimer = window.setInterval(() => send({ op: "ping" }), 20_000);
          break;
        case "snapshot":
          if (data?.quotes) queueQuotes(data.quotes);
          if (data?.klines) applyKlineMap(data.klines);
          handlers.onTradeData?.(data ?? {}, true);
          break;
        case "diff":
          if (data?.quotes) queueQuotes(data.quotes);
          handlers.onTradeData?.(data ?? {}, false);
          if (data?.klines) applyKlineMap(data.klines);
          break;
        default:
          break;
      }
    };
    socket.onclose = () => {
      online = false;
      handlers.onStatus?.("offline");
      window.clearInterval(pingTimer);
      if (!closed) {
        const delay = Math.min(10_000, 300 * 2 ** retry++);
        reconnectTimer = window.setTimeout(connect, delay);
      }
    };
    socket.onerror = () => socket?.close();
  };

  connect();

  return {
    subscribe(nextSymbols, nextKlines = [], nextTopics = []) {
      let changed = false;
      for (const symbol of nextSymbols) {
        if (symbol && !symbols.has(symbol)) {
          symbols.add(symbol);
          changed = true;
        }
      }
      for (const kline of nextKlines) {
        if (!klines.has(klineKey(kline))) {
          klines.set(klineKey(kline), kline);
          changed = true;
        }
      }
      for (const topic of nextTopics) {
        if (!topics.has(topic)) {
          topics.add(topic);
          changed = true;
        }
      }
      if (changed && online) sendSubscribe();
    },
    setSubscription(nextSymbols, nextKlines, nextTopics) {
      const nextSymbolSet = new Set(nextSymbols.filter(Boolean));
      const nextKlineMap = new Map(nextKlines.map((kline) => [klineKey(kline), kline]));
      const nextTopicSet = new Set(nextTopics);
      const releasedSymbols = [...symbols].filter((symbol) => !nextSymbolSet.has(symbol));
      const releasedKlines = [...klines.values()].filter(
        (kline) => !nextKlineMap.has(klineKey(kline)),
      );
      const addedSymbols = [...nextSymbolSet].filter((symbol) => !symbols.has(symbol));
      const addedKlines = [...nextKlineMap.values()].filter(
        (kline) => !klines.has(klineKey(kline)),
      );
      const topicsChanged =
        nextTopicSet.size !== topics.size ||
        [...nextTopicSet].some((topic) => !topics.has(topic));

      symbols.clear();
      for (const symbol of nextSymbolSet) symbols.add(symbol);
      klines.clear();
      for (const [key, kline] of nextKlineMap) klines.set(key, kline);
      topics.clear();
      for (const topic of nextTopicSet) topics.add(topic);

      if (!online) return;
      if (
        !addedSymbols.length &&
        !addedKlines.length &&
        !topicsChanged &&
        !releasedSymbols.length &&
        !releasedKlines.length
      ) {
        return;
      }
      if (releasedSymbols.length || releasedKlines.length) {
        send({
          op: "subscribe",
          release: true,
          symbols: releasedSymbols,
          klines: releasedKlines,
        });
      }
      if (addedSymbols.length || addedKlines.length || topicsChanged) {
        sendSubscribe();
      }
    },
    close() {
      closed = true;
      window.clearTimeout(reconnectTimer);
      window.clearInterval(pingTimer);
      if (quoteFrame !== undefined) {
        if (typeof window.cancelAnimationFrame === "function") {
          window.cancelAnimationFrame(quoteFrame);
        } else {
          window.clearTimeout(quoteFrame);
        }
        flushQuotes();
      }
      socket?.close();
    },
  };
}
