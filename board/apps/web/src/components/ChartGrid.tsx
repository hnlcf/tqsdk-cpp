import { For, Show, createMemo, createSignal } from "solid-js";
import type { Quote } from "../api/client";
import type { OHLCV } from "../indicators/indicators";
import type { Theme } from "../chart/theme";
import KLineChart from "../chart/KLineChart";
import IntradayChart from "../chart/IntradayChart";
import { formatPrice, quoteChange } from "../lib/format";
import { instrumentName } from "../lib/instruments";

export interface ChartGridCell {
  symbol: string;
  quote?: Quote;
  bars: OHLCV[];
  decimals: number;
}

interface Props {
  grid: "2x2" | "2x4";
  cells: ChartGridCell[];
  watchlist: string[];
  mode: "kline" | "time";
  period: string;
  periods: Array<{ id: string; label: string }>;
  onPeriod: (period: string) => void;
  onMode: (mode: "kline" | "time") => void;
  periodLabel: string;
  theme: Theme;
  selected: string;
  onSelect: (symbol: string) => void;
  onChangeSymbol: (index: number, symbol: string) => void;
  hasOlderHistory?: (index: number) => boolean;
  loadingOlder?: (index: number) => boolean;
  onLoadOlder?: (index: number) => void;
}

/**
 * Dense multi-chart workspace inspired by the Q7 grid. Each cell owns its
 * symbol and chart data; period/theme stay synchronized at the workspace level.
 */
export default function ChartGrid(props: Props) {
  const [syncTime, setSyncTime] = createSignal<number | undefined>();
  const count = () => (props.grid === "2x2" ? 4 : 8);
  const visible = createMemo(() => props.cells.slice(0, count()));
  const symbols = createMemo(() =>
    [...new Set([...props.watchlist, ...visible().map((cell) => cell.symbol)])].filter(Boolean),
  );

  return (
    <section class="chart-grid-shell">
      <div class="grid-toolbar">
        <button
          type="button"
          class={props.mode === "time" ? "active" : ""}
          onClick={() => props.onMode("time")}
        >
          分时
        </button>
        <For each={props.periods}>
          {(item) => (
            <button
              type="button"
              class={props.mode === "kline" && props.period === item.id ? "active" : ""}
              onClick={() => props.onPeriod(item.id)}
            >
              {item.label}
            </button>
          )}
        </For>
        <span class="grid-toolbar-hint">{props.grid === "2x2" ? "2×2" : "2×4"} 联动</span>
      </div>
      <section class={`chart-grid chart-grid-${props.grid}`} aria-label="多图网格">
      <For each={visible()}>
        {(cell, index) => {
          const change = createMemo(() => quoteChange(cell.quote));
          const decimals = () => Math.max(0, Math.min(6, cell.decimals || 2));
          const current = () => cell.symbol === props.selected;
          return (
            <article
              class={`grid-cell ${current() ? "active" : ""}`}
              onClick={() => props.onSelect(cell.symbol)}
            >
              <header class="grid-cell-head">
                <select
                  aria-label={`图表 ${index() + 1} 合约`}
                  value={cell.symbol}
                  onClick={(event) => event.stopPropagation()}
                  onChange={(event) => {
                    event.stopPropagation();
                    props.onChangeSymbol(index(), event.currentTarget.value);
                  }}
                >
                  <For each={symbols()}>
                    {(symbol) => (
                      <option value={symbol}>
                        {symbol} · {instrumentName(symbol)}
                      </option>
                    )}
                  </For>
                </select>
                <span class={`grid-cell-price mono ${change().change >= 0 ? "positive" : "negative"}`}>
                  {formatPrice(cell.quote?.last_price, decimals())}
                </span>
                <span class={`grid-cell-change mono ${change().change >= 0 ? "positive" : "negative"}`}>
                  {change().change >= 0 ? "+" : ""}
                  {change().pct.toFixed(2)}%
                </span>
                <span class="grid-cell-period">{props.periodLabel}</span>
              </header>
              <div class="grid-cell-chart">
                <Show
                  when={props.mode === "kline"}
                  fallback={
                    <IntradayChart
                      bars={cell.bars}
                      symbol={cell.symbol}
                      theme={props.theme}
                      priceDecimals={decimals()}
                      preClose={cell.quote?.pre_close}
                      average={cell.quote?.average}
                    />
                  }
                >
                  <KLineChart
                    bars={cell.bars}
                    last={cell.bars.at(-1)}
                    symbol={cell.symbol}
                    resetKey={`${cell.symbol}|grid`}
                    theme={props.theme}
                    priceDecimals={decimals()}
                    syncTime={syncTime()}
                    onCrosshairTime={setSyncTime}
                    hasOlderHistory={props.hasOlderHistory?.(index())}
                    loadingOlder={props.loadingOlder?.(index())}
                    onLoadOlder={() => props.onLoadOlder?.(index())}
                  />
                </Show>
              </div>
            </article>
          );
        }}
      </For>
      </section>
    </section>
  );
}
