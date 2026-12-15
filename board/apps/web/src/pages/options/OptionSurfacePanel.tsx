import { For, Show, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import { virtualWindow } from "../../lib/virtual";
import type { SurfaceRow } from "./optionData";

export type { SurfaceRow } from "./optionData";

interface Props {
  rows: SurfaceRow[];
  model: "european" | "american";
  steps: number;
  error: string;
}

const SURFACE_ROW_HEIGHT = 34;
const SURFACE_FALLBACK_VIEWPORT = 420;

export default function OptionSurfacePanel(props: Props) {
  const [scrollTop, setScrollTop] = createSignal(0);
  const [viewport, setViewport] = createSignal(SURFACE_FALLBACK_VIEWPORT);
  let scroller: HTMLDivElement | undefined;

  const measure = () => {
    if (scroller) setViewport(scroller.clientHeight || SURFACE_FALLBACK_VIEWPORT);
  };

  onMount(() => {
    measure();
    window.addEventListener("resize", measure);
    onCleanup(() => window.removeEventListener("resize", measure));
  });

  const surfaceWindow = createMemo(() =>
    virtualWindow(props.rows.length, scrollTop(), viewport(), SURFACE_ROW_HEIGHT, 8),
  );
  const visibleRows = createMemo(() => {
    const range = surfaceWindow();
    return props.rows.slice(range.start, range.end);
  });

  return (
    <div class="panel data-panel option-surface-panel">
      <div class="panel-heading">
        <div>
          <span class="eyebrow">VOL SURFACE</span>
          <h2>隐含波动率曲面</h2>
        </div>
        <span class="muted">
          {props.model === "american" ? "美式 CRR" : "欧式 BS"} · {props.steps} 步 ·{" "}
          {props.rows.length} 行
        </span>
      </div>
      <div
        ref={scroller}
        class="table-scroll option-surface-scroll"
        onScroll={(event) => setScrollTop(event.currentTarget.scrollTop)}
      >
        <table class="option-surface-table">
          <thead>
            <tr>
              <th>到期</th>
              <th>距到期</th>
              <th>行权价</th>
              <th>类型</th>
              <th>市场价</th>
              <th>IV</th>
              <th>理论价</th>
              <th>Delta</th>
              <th>Gamma</th>
            </tr>
          </thead>
          <tbody>
            <Show when={surfaceWindow().paddingTop > 0}>
              <tr aria-hidden="true">
                <td colSpan={9} style={{ height: `${surfaceWindow().paddingTop}px`, padding: 0 }} />
              </tr>
            </Show>
            <For each={visibleRows()}>
              {(row) => (
                <tr>
                  <td class="mono">{new Date(row.expire * 1000).toLocaleDateString("zh-CN")}</td>
                  <td class="mono">{row.expiryTime.toFixed(3)}y</td>
                  <td class="mono strong">{row.strike}</td>
                  <td class={row.right === "CALL" ? "positive" : "negative"}>{row.right}</td>
                  <td class="mono">{row.market_price === null ? "—" : row.market_price.toFixed(2)}</td>
                  <td class="mono">
                    {row.implied_volatility === null
                      ? "—"
                      : `${(row.implied_volatility * 100).toFixed(2)}%`}
                  </td>
                  <td class="mono">{row.price.toFixed(4)}</td>
                  <td class="mono">{row.greeks.delta.toFixed(4)}</td>
                  <td class="mono">{row.greeks.gamma.toFixed(4)}</td>
                </tr>
              )}
            </For>
            <Show when={surfaceWindow().paddingBottom > 0}>
              <tr aria-hidden="true">
                <td
                  colSpan={9}
                  style={{ height: `${surfaceWindow().paddingBottom}px`, padding: 0 }}
                />
              </tr>
            </Show>
          </tbody>
        </table>
        <Show when={props.rows.length === 0}>
          <div class="empty-state">{props.error || "正在计算波动率曲面"}</div>
        </Show>
      </div>
    </div>
  );
}
