import { Index, Show } from "solid-js";
import type { TradeSnapshot } from "../../api/client";
import { formatPrice, formatVolume } from "../../lib/format";
import type { VirtualWindow } from "../../lib/virtual";
import { DIRECTION_LABEL, OFFSET_LABEL, tradeDateTime } from "./labels";

interface Props {
  rows: TradeSnapshot[];
  windowing: VirtualWindow;
}

export default function TradesTable(props: Props) {
  return (
    <table class="trades-table">
      <colgroup>
        <col style={{ width: "24%" }} />
        <col style={{ width: "14%" }} />
        <col style={{ width: "20%" }} />
        <col style={{ width: "10%" }} />
        <col style={{ width: "10%" }} />
        <col style={{ width: "12%" }} />
        <col style={{ width: "10%" }} />
      </colgroup>
      <thead>
        <tr>
          <th>datetime</th>
          <th>成交号</th>
          <th>合约</th>
          <th>方向</th>
          <th>开平</th>
          <th>价格</th>
          <th>手数</th>
        </tr>
      </thead>
      <tbody>
        <Show when={props.windowing.paddingTop > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
            <td colSpan={7} />
          </tr>
        </Show>
        <Index each={props.rows}>
          {(row) => (
            <tr>
              <td class="mono">{tradeDateTime(row().trade_date_time)}</td>
              <td class="mono">{row().trade_id}</td>
              <td>{row().instrument_id}</td>
              <td class={row().direction === "BUY" ? "positive" : "negative"}>
                {DIRECTION_LABEL[row().direction ?? ""] ?? row().direction ?? "—"}
              </td>
              <td>{OFFSET_LABEL[row().offset ?? ""] ?? row().offset ?? "—"}</td>
              <td class="mono">{formatPrice(row().price, 2)}</td>
              <td class="mono">{formatVolume(row().volume)}</td>
            </tr>
          )}
        </Index>
        <Show when={props.windowing.paddingBottom > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingBottom}px` }}>
            <td colSpan={7} />
          </tr>
        </Show>
      </tbody>
    </table>
  );
}
