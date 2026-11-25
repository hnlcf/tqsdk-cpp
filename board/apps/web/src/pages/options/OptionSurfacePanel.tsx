import { For, Show } from "solid-js";
import type { OptionSurfaceRow } from "../../api/client";

export interface SurfaceRow extends OptionSurfaceRow {
  expire: number;
  expiryTime: number;
  atmStrike?: number;
}

interface Props {
  rows: SurfaceRow[];
  model: "european" | "american";
  steps: number;
  error: string;
}

export default function OptionSurfacePanel(props: Props) {
  return (
    <div class="panel data-panel option-surface-panel">
      <div class="panel-heading">
        <div>
          <span class="eyebrow">VOL SURFACE</span>
          <h2>隐含波动率曲面</h2>
        </div>
        <span class="muted">
          {props.model === "american" ? "美式 CRR" : "欧式 BS"} · {props.steps} 步
        </span>
      </div>
      <div class="table-scroll">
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
            <For each={props.rows}>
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
          </tbody>
        </table>
        <Show when={props.rows.length === 0}>
          <div class="empty-state">{props.error || "正在计算波动率曲面"}</div>
        </Show>
      </div>
    </div>
  );
}
