import { Index, Show } from "solid-js";
import type { OrderSnapshot } from "../../api/client";
import { formatPrice, formatVolume } from "../../lib/format";
import type { VirtualWindow } from "../../lib/virtual";
import { DIRECTION_LABEL, OFFSET_LABEL } from "./labels";

interface Props {
  rows: OrderSnapshot[];
  windowing: VirtualWindow;
  onCancel: (orderId: string) => void;
}

export default function OrdersTable(props: Props) {
  return (
    <table class="orders-table">
      <colgroup>
        <col style={{ width: "12%" }} />
        <col style={{ width: "14%" }} />
        <col style={{ width: "8%" }} />
        <col style={{ width: "8%" }} />
        <col style={{ width: "10%" }} />
        <col style={{ width: "8%" }} />
        <col style={{ width: "8%" }} />
        <col style={{ width: "23%" }} />
        <col style={{ width: "9%" }} />
      </colgroup>
      <thead>
        <tr>
          <th>订单号</th>
          <th>合约</th>
          <th>方向</th>
          <th>开平</th>
          <th>价格</th>
          <th>手数</th>
          <th>剩余</th>
          <th>状态</th>
          <th>操作</th>
        </tr>
      </thead>
      <tbody>
        <Show when={props.windowing.paddingTop > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
            <td colSpan={9} />
          </tr>
        </Show>
        <Index each={props.rows}>
          {(row) => (
            <tr>
              <td class="mono">{row().order_id}</td>
              <td>{row().instrument_id}</td>
              <td class={row().direction === "BUY" ? "positive" : "negative"}>
                {DIRECTION_LABEL[row().direction ?? ""] ?? row().direction ?? "—"}
              </td>
              <td>{OFFSET_LABEL[row().offset ?? ""] ?? row().offset ?? "—"}</td>
              <td class="mono">{formatPrice(row().limit_price, 2)}</td>
              <td class="mono">{formatVolume(row().volume_orign)}</td>
              <td class="mono">{formatVolume(row().volume_left)}</td>
              <td
                class="order-status-cell"
                title={row().last_msg || row().status || (row().is_dead ? "FINISHED" : "ALIVE")}
              >
                <span class={`order-status ${row().is_dead ? "done" : "alive"}`}>
                  {row().last_msg || row().status || (row().is_dead ? "FINISHED" : "ALIVE")}
                </span>
              </td>
              <td>
                <Show when={!row().is_dead}>
                  <button
                    type="button"
                    class="table-action"
                    onClick={(event) => {
                      event.stopPropagation();
                      props.onCancel(row().order_id);
                    }}
                  >
                    撤单
                  </button>
                </Show>
              </td>
            </tr>
          )}
        </Index>
        <Show when={props.windowing.paddingBottom > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingBottom}px` }}>
            <td colSpan={9} />
          </tr>
        </Show>
      </tbody>
    </table>
  );
}
