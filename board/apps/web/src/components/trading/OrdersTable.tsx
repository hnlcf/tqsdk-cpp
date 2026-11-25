import { For, Index, Show } from "solid-js";
import type { OrderSnapshot } from "../../api/client";
import { formatPrice, formatVolume } from "../../lib/format";
import type { OrderSort, OrderSortKey } from "../../lib/tablePreferences";
import type { VirtualWindow } from "../../lib/virtual";
import { orderStatusText } from "./blotterSort";
import { DIRECTION_LABEL, OFFSET_LABEL, tradeDateTime } from "./labels";
import SortHeader from "./SortHeader";

interface Props {
  rows: OrderSnapshot[];
  windowing: VirtualWindow;
  sort: OrderSort;
  onSort: (id: OrderSortKey) => void;
  onCancel: (orderId: string) => void;
}

const ORDER_COLUMNS: Array<{ id: OrderSortKey; label: string; width: string }> = [
  { id: "insert_date_time", label: "datetime", width: "16%" },
  { id: "order_id", label: "订单号", width: "11%" },
  { id: "instrument_id", label: "合约", width: "13%" },
  { id: "direction", label: "方向", width: "7%" },
  { id: "offset", label: "开平", width: "7%" },
  { id: "limit_price", label: "价格", width: "9%" },
  { id: "volume_orign", label: "手数", width: "7%" },
  { id: "volume_left", label: "剩余", width: "7%" },
  { id: "status", label: "状态", width: "16%" },
];

function renderOrderCell(row: OrderSnapshot, id: OrderSortKey) {
  switch (id) {
    case "insert_date_time":
      return <td class="mono">{tradeDateTime(row.insert_date_time)}</td>;
    case "order_id":
      return <td class="mono">{row.order_id}</td>;
    case "instrument_id":
      return <td>{row.instrument_id}</td>;
    case "direction":
      return (
        <td class={row.direction === "BUY" ? "positive" : "negative"}>
          {DIRECTION_LABEL[row.direction ?? ""] ?? row.direction ?? "—"}
        </td>
      );
    case "offset":
      return <td>{OFFSET_LABEL[row.offset ?? ""] ?? row.offset ?? "—"}</td>;
    case "limit_price":
      return <td class="mono">{formatPrice(row.limit_price, 2)}</td>;
    case "volume_orign":
      return <td class="mono">{formatVolume(row.volume_orign)}</td>;
    case "volume_left":
      return <td class="mono">{formatVolume(row.volume_left)}</td>;
    case "status": {
      const text = orderStatusText(row);
      return (
        <td class="order-status-cell" title={text}>
          <span class={`order-status ${row.is_dead ? "done" : "alive"}`}>{text}</span>
        </td>
      );
    }
  }
}

export default function OrdersTable(props: Props) {
  return (
    <table class="orders-table">
      <colgroup>
        <For each={ORDER_COLUMNS}>{(column) => <col style={{ width: column.width }} />}</For>
        <col style={{ width: "7%" }} />
      </colgroup>
      <thead>
        <tr>
          <For each={ORDER_COLUMNS}>
            {(column) => (
              <SortHeader
                label={column.label}
                active={props.sort.id === column.id}
                direction={props.sort.direction}
                onClick={() => props.onSort(column.id)}
              />
            )}
          </For>
          <th>操作</th>
        </tr>
      </thead>
      <tbody>
        <Show when={props.windowing.paddingTop > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
            <td colSpan={10} />
          </tr>
        </Show>
        <Index each={props.rows}>
          {(row) => (
            <Show when={row()} keyed>
              {(item) => (
                <tr>
                  <For each={ORDER_COLUMNS}>
                    {(column) => renderOrderCell(item, column.id)}
                  </For>
                  <td>
                    <Show when={!item.is_dead}>
                      <button
                        type="button"
                        class="table-action"
                        onClick={(event) => {
                          event.stopPropagation();
                          props.onCancel(item.order_id);
                        }}
                      >
                        撤单
                      </button>
                    </Show>
                  </td>
                </tr>
              )}
            </Show>
          )}
        </Index>
        <Show when={props.windowing.paddingBottom > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingBottom}px` }}>
            <td colSpan={10} />
          </tr>
        </Show>
      </tbody>
    </table>
  );
}
