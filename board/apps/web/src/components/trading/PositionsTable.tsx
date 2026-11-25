import { For, Index, Show } from "solid-js";
import { formatMoney, formatPrice, formatVolume } from "../../lib/format";
import {
  POSITION_COLUMN_LABELS,
  type PositionColumnId,
  type PositionColumnPreference,
} from "../../lib/tablePreferences";
import type { VirtualWindow } from "../../lib/virtual";
import { ratioText } from "./labels";
import type { PositionRow, PositionSort } from "./positionRows";

interface Props {
  rows: PositionRow[];
  columns: PositionColumnPreference[];
  colSpan: number;
  tableWidth: number;
  windowing: VirtualWindow;
  selected: string;
  ready: boolean;
  sort: PositionSort;
  onSort: (id: PositionColumnId) => void;
  onSelect: (symbol: string) => void;
  onReverse?: (row: PositionRow) => void;
  onRoll?: (row: PositionRow) => void;
}

function renderCell(column: PositionColumnPreference, row: PositionRow) {
  const style = { width: `${column.width}px` };
  switch (column.id) {
    case "symbol":
      return <td class="mono strong" style={style}>{row.symbol}</td>;
    case "name":
      return <td style={style}>{row.name}</td>;
    case "direction":
      return (
        <td
          style={style}
          class={row.direction === "多" ? "positive" : row.direction === "空" ? "negative" : ""}
        >
          {row.direction}
        </td>
      );
    case "total":
      return <td class="mono strong" style={style}>{formatVolume(row.total)}</td>;
    case "openAverage":
      return <td class="mono" style={style}>{formatPrice(row.openAverage, row.decimals)}</td>;
    case "lastPrice":
      return <td class="mono" style={style}>{formatPrice(row.lastPrice, row.decimals)}</td>;
    case "margin":
      return <td class="mono" style={style}>{formatMoney(row.margin)}</td>;
    case "profit":
      return (
        <td style={style} class={row.profit >= 0 ? "positive" : "negative"}>
          {formatMoney(row.profit)}
        </td>
      );
    case "profitRatio":
      return (
        <td style={style} class={row.profit >= 0 ? "positive" : "negative"}>
          {ratioText(row.profitRatio)}
        </td>
      );
    case "marketValue":
      return <td class="mono" style={style}>{formatMoney(row.marketValue)}</td>;
    case "capitalRatio":
      return <td class="mono" style={style}>{ratioText(row.capitalRatio)}</td>;
  }
}

export default function PositionsTable(props: Props) {
  return (
    <table
      class="positions-table"
      style={{ "min-width": `${props.tableWidth}px` }}
    >
      <colgroup>
        <For each={props.columns}>
          {(column) => <col style={{ width: `${column.width}px` }} />}
        </For>
        <col style={{ width: "120px" }} />
      </colgroup>
      <thead>
        <tr>
          <For each={props.columns}>
            {(column) => (
              <th
                class={props.sort.id === column.id ? "sorted" : ""}
                aria-sort={
                  props.sort.id !== column.id
                    ? "none"
                    : props.sort.direction === "asc"
                      ? "ascending"
                      : "descending"
                }
              >
                <button
                  type="button"
                  class="position-sort"
                  title={`按${POSITION_COLUMN_LABELS[column.id]}排序`}
                  onClick={() => props.onSort(column.id)}
                >
                  {POSITION_COLUMN_LABELS[column.id]}
                  <span class="position-sort-arrow" aria-hidden="true">
                    {props.sort.id === column.id
                      ? props.sort.direction === "asc"
                        ? "↑"
                        : "↓"
                      : "↕"}
                  </span>
                </button>
              </th>
            )}
          </For>
          <th>操作</th>
        </tr>
      </thead>
      <tbody>
        <Show when={props.windowing.paddingTop > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
            <td colSpan={props.colSpan} />
          </tr>
        </Show>
        <Index each={props.rows}>
          {(row) => (
            <tr
              class={props.selected === row().symbol ? "selected" : ""}
              onClick={() => props.onSelect(row().symbol)}
            >
              <Show when={row()} keyed>
                {(item) => (
                  <For each={props.columns}>
                    {(column) => renderCell(column, item)}
                  </For>
                )}
              </Show>
              <td class="row-actions">
                <Show when={props.onReverse}>
                  <button
                    type="button"
                    class="table-action"
                    disabled={!props.ready}
                    onClick={(event) => {
                      event.stopPropagation();
                      if (props.ready) props.onReverse?.(row());
                    }}
                  >
                    反手
                  </button>
                </Show>
                <Show when={props.onRoll}>
                  <button
                    type="button"
                    class="table-action"
                    disabled={!props.ready}
                    onClick={(event) => {
                      event.stopPropagation();
                      if (props.ready) props.onRoll?.(row());
                    }}
                  >
                    移仓
                  </button>
                </Show>
              </td>
            </tr>
          )}
        </Index>
        <Show when={props.windowing.paddingBottom > 0}>
          <tr class="virtual-spacer" style={{ height: `${props.windowing.paddingBottom}px` }}>
            <td colSpan={props.colSpan} />
          </tr>
        </Show>
      </tbody>
    </table>
  );
}
