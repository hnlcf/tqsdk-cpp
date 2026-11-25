import { For, Index, Show } from "solid-js";
import type { OHLCV } from "../../indicators/indicators";
import type { WasmSeries } from "../../indicators/wasm/types";
import type { ChartPositionLine } from "../../lib/positionLines";
import { formatLegendPrice } from "../seriesMapping";
import { formatIndicatorValue, indicatorValueAt } from "./seriesData";

export interface PaneLegend {
  pane: number;
  top: number;
  items: WasmSeries[];
}

interface Props {
  symbol: string;
  legendBar?: OHLCV;
  legendIndex: number;
  decimals: number;
  wasmSeries?: WasmSeries[];
  paneLegends: PaneLegend[];
  positionLines?: ChartPositionLine[];
  loadingOlder?: boolean;
}

export default function KLineOverlay(props: Props) {
  return (
    <>
      <div class="chart-legend">
        <span class="chart-symbol">{props.symbol}</span>
        <span>
          O {formatLegendPrice(props.legendBar?.open, props.decimals)} H{" "}
          {formatLegendPrice(props.legendBar?.high, props.decimals)} L{" "}
          {formatLegendPrice(props.legendBar?.low, props.decimals)} C{" "}
          {formatLegendPrice(props.legendBar?.close, props.decimals)}
        </span>
        <span>VOL {props.legendBar?.volume?.toLocaleString("zh-CN") ?? "—"}</span>
        <For each={(props.wasmSeries ?? []).filter((item) => item.pane === "main")}>
          {(item) => (
            <span class="chart-wasm" title="WASM indicator" style={{ color: item.color }}>
              <span class="chart-wasm-name">{item.title}</span>{" "}
              <span class="chart-wasm-value">
                {formatIndicatorValue(indicatorValueAt(item, props.legendIndex))}
              </span>
            </span>
          )}
        </For>
        <span class="chart-credit">TradingView Lightweight Charts</span>
      </div>
      <Show when={(props.positionLines?.length ?? 0) > 0}>
        <div class="chart-position-lines" aria-label="当前合约持仓">
          <Index each={props.positionLines ?? []}>
            {(line) => (
              <span
                class={`chart-position-line ${line().side.toLowerCase()}`}
                data-position-side={line().side}
              >
                {line().label}
              </span>
            )}
          </Index>
        </div>
      </Show>
      <For each={props.paneLegends}>
        {(legend) => (
          <div class="pane-legend" style={{ top: `${legend.top}px` }}>
            <For each={legend.items}>
              {(item) => (
                <span class="pane-legend-entry" style={{ color: item.color }}>
                  <span class="pane-legend-name">{item.title}</span>{" "}
                  <span class="pane-legend-value">
                    {formatIndicatorValue(indicatorValueAt(item, props.legendIndex))}
                  </span>
                </span>
              )}
            </For>
          </div>
        )}
      </For>
      <Show when={props.loadingOlder}>
        <div class="chart-history-loading" role="status">
          加载更早 K 线…
        </div>
      </Show>
    </>
  );
}
