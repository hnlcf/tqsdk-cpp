import { createEffect, createSignal, untrack, type Accessor } from "solid-js";
import type { Quote } from "../api/client";
import type { TapeRow } from "../components/TradeTapePanel";
import { finite } from "../lib/format";

/** Keeps the tape and ticket price tied to the selected symbol and live quotes. */
export function useTapeFeed(
  selected: Accessor<string>,
  quotes: Accessor<Record<string, Quote>>,
) {
  const [tape, setTape] = createSignal<TapeRow[]>([]);
  const [ticketPrice, setTicketPrice] = createSignal(0);
  const [ticketSideHint, setTicketSideHint] = createSignal<"BUY" | "SELL" | "">("");
  let tapeSequence = 0;
  let priceSymbol = "";
  const lastVolume = new Map<string, number>();
  const lastPrice = new Map<string, number>();

  function recordTape(symbol: string, quote: Quote) {
    const previousVolume = lastVolume.get(symbol);
    const previousPrice = lastPrice.get(symbol);
    if (finite(quote.volume)) lastVolume.set(symbol, quote.volume);
    if (finite(quote.last_price)) lastPrice.set(symbol, quote.last_price);
    if (symbol !== selected() || !finite(quote.volume) || !finite(quote.last_price)) return;
    if (previousVolume === undefined || quote.volume <= previousVolume || quote.last_price <= 0) {
      return;
    }
    const side: "BUY" | "SELL" =
      previousPrice === undefined || quote.last_price >= previousPrice ? "BUY" : "SELL";
    const row: TapeRow = {
      id: ++tapeSequence,
      time: new Date().toLocaleTimeString("zh-CN", { hour12: false }),
      price: quote.last_price,
      volume: quote.volume - previousVolume,
      side,
    };
    setTape((previous) => [row, ...previous].slice(0, 80));
  }

  createEffect(() => {
    selected();
    untrack(() => {
      setTape([]);
      lastVolume.clear();
      lastPrice.clear();
    });
  });

  createEffect(() => {
    const symbol = selected();
    const quote = quotes()[symbol];
    if (priceSymbol !== symbol) {
      priceSymbol = symbol;
      setTicketPrice(finite(quote?.last_price) ? quote.last_price : 0);
    } else if (!(untrack(() => ticketPrice()) > 0) && finite(quote?.last_price)) {
      setTicketPrice(quote.last_price);
    }
  });

  createEffect(() => {
    selected();
    setTicketSideHint("");
  });

  return {
    tape,
    ticketPrice,
    ticketSideHint,
    setTicketPrice,
    setTicketSideHint,
    recordTape,
  };
}
