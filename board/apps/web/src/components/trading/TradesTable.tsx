import { For, Index, Show } from "solid-js";
import type { TradeSnapshot } from "../../api/client";
import { formatPrice, formatVolume } from "../../lib/format";
import type { TradeSort, TradeSortKey } from "../../lib/tablePreferences";
import type { VirtualWindow } from "../../lib/virtual";
import { DIRECTION_LABEL, OFFSET_LABEL, tradeDateTime } from "./labels";
import SortHeader from "./SortHeader";

interface Props {
  rows: TradeSnapshot[];
  windowing: VirtualWindow;
  sort: TradeSort;
  onSort: (id: TradeSortKey) => void;
}

const TRADE_COLUMNS: Array<{ id: TradeSortKey; label: string; width: string }> = [
  { id: "trade_date_time", label: "datetime", width: "24%" },
  { id: "trade_id", label: "成交号", width: "14%" },
  { id: "instrument_id", label: "合约", width: "20%" },
  { id: "direction", label: "方向", width: "10%" },
  { id: "offset", label: "开平", width: "10%" },
  { id: "price", label: "价格", width: "12%" },
  { id: "volume", label: "手数", width: "10%" },
];

function renderTradeCell(row: TradeSnapshot, id: TradeSortKey) {
  switch (id) {
    case "trade_date_time":
      return <td class="mono">{tradeDateTime(row.trade_date_time)}</td>;
    case "trade_id":
      return <td class="mono">{row.trade_id}</td>;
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
    case "price":
      return <td class="mono">{formatPrice(row.price, 2)}</td>;
    case "volume":
      return <td class="mono">{formatVolume(row.volume)}</td>;
  }
}

export default function TradesTable(props: Props) {
  return (
    <table class="trades-table">
      <colgroup>
        <For each={TRADE_COLUMNS}>{(column) => <col style={{ width: column.width }} />}</For>
      </colgroup>
      <thead>
        <tr>
          <For each={TRADE_COLUMNS}>
            {(column) => (
              <SortHeader
                label={column.label}
                active={props.sort.id === column.id}
                direction={props.sort.direction}
                onClick={() => props.onSort(column.id)}
              />
            )}
          </For>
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
            <Show when={row()} keyed>
              {(item) => (
                <tr>
                  <For each={TRADE_COLUMNS}>
                    {(column) => renderTradeCell(item, column.id)}
                  </For>
                </tr>
              )}
            </Show>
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
