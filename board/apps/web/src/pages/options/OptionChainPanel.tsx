import { For, Show, type JSX } from "solid-js";
import type { OptionChainItem } from "../../api/client";
import type { PayoffLeg } from "../../components/PayoffChart";
import PayoffChart from "../../components/PayoffChart";
import type { VirtualWindow } from "../../lib/virtual";
import {
  CALL_COLUMNS,
  WING_COLUMNS,
  WING_COLUMN_LABEL,
  WING_COLUMN_WIDTH,
  WING_TABLE_WIDTH,
  type WingColumn,
} from "./optionChainLayout";

export interface OptionChainRow {
  strike: number;
  call?: OptionChainItem;
  put?: OptionChainItem;
}

interface Props {
  rows: OptionChainRow[];
  visibleRows: OptionChainRow[];
  windowing: VirtualWindow;
  selectedCount: number;
  wingRange: number;
  wingShift: number;
  payoffSpot: number;
  payoffLegs: PayoffLeg[];
  payoffDefaultIv: number;
  payoffDays: number;
  payoffKey: string;
  onHoverStrike: (strike?: number) => void;
  onFocusOption: (item?: OptionChainItem) => void;
  onRemovePayoff: (id: string) => void;
  onWingShift: (value: number) => void;
  onWingScroll: (
    side: "call" | "put",
    event: Event & { currentTarget: HTMLDivElement },
  ) => void;
  onWingWheel: (event: WheelEvent) => void;
  onOptionScroll: (event: Event & { currentTarget: HTMLDivElement }) => void;
  setOptionPanel: (element: HTMLDivElement) => void;
  setCallWing: (element: HTMLDivElement) => void;
  setPutWing: (element: HTMLDivElement) => void;
  setCallHeadViewport: (element: HTMLDivElement) => void;
  setPutHeadViewport: (element: HTMLDivElement) => void;
  wingColumnCell: (
    item: OptionChainItem | undefined,
    side: "call" | "put",
    column: WingColumn,
  ) => JSX.Element;
  optionRowClass: (row: OptionChainRow) => string;
}

function wingHeaderCells(columns: readonly WingColumn[]) {
  return (
    <For each={columns}>
      {(column) => (
        <th class={`option-wing-col col-${column}`} title={WING_COLUMN_LABEL[column]}>
          {WING_COLUMN_LABEL[column]}
        </th>
      )}
    </For>
  );
}

function wingColGroup(columns: readonly WingColumn[]) {
  return (
    <colgroup>
      <For each={columns}>
        {(column) => <col style={{ width: `${WING_COLUMN_WIDTH[column]}px` }} />}
      </For>
    </colgroup>
  );
}

export default function OptionChainPanel(props: Props) {
  return (
    <div class="option-chain-layout">
      <div class="panel data-panel option-panel">
        <div class="option-head">
          <div class="option-head-wing">
            <div class="option-head-label positive">认购 CALLS</div>
            <div class="option-head-viewport" ref={props.setCallHeadViewport}>
              <table
                class="option-head-table option-head-call"
                style={{ width: "100%", "min-width": `${WING_TABLE_WIDTH}px` }}
              >
                {wingColGroup(CALL_COLUMNS)}
                <thead>
                  <tr>{wingHeaderCells(CALL_COLUMNS)}</tr>
                </thead>
              </table>
            </div>
          </div>
          <div class="option-head-strike">
            <div class="option-head-label">行权价</div>
            <div class="option-head-strike-cell">行权价</div>
          </div>
          <div class="option-head-wing">
            <div class="option-head-label negative">认沽 PUTS</div>
            <div class="option-head-viewport" ref={props.setPutHeadViewport}>
              <table
                class="option-head-table option-head-put"
                style={{ width: "100%", "min-width": `${WING_TABLE_WIDTH}px` }}
              >
                {wingColGroup(WING_COLUMNS)}
                <thead>
                  <tr>{wingHeaderCells(WING_COLUMNS)}</tr>
                </thead>
              </table>
            </div>
          </div>
        </div>

        <div ref={props.setOptionPanel} class="option-body" onScroll={props.onOptionScroll}>
          <div class="option-body-grid" onPointerLeave={() => props.onHoverStrike(undefined)}>
            <div
              ref={props.setCallWing}
              class="option-wing option-wing-call"
              onScroll={(event) => props.onWingScroll("call", event)}
              onWheel={props.onWingWheel}
            >
              <table
                class="option-table option-wing-table"
                style={{ width: "100%", "min-width": `${WING_TABLE_WIDTH}px` }}
                aria-label="认购期权报价"
              >
                {wingColGroup(CALL_COLUMNS)}
                <tbody>
                  <Show when={props.windowing.paddingTop > 0}>
                    <tr class="option-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
                      <td colSpan={10} />
                    </tr>
                  </Show>
                  <For each={props.visibleRows}>
                    {(row) => (
                      <tr
                        class={props.optionRowClass(row)}
                        onPointerEnter={() => props.onHoverStrike(row.strike)}
                        onClick={() => props.onFocusOption(row.call)}
                      >
                        <For each={CALL_COLUMNS}>
                          {(column) => props.wingColumnCell(row.call, "call", column)}
                        </For>
                      </tr>
                    )}
                  </For>
                  <Show when={props.windowing.paddingBottom > 0}>
                    <tr
                      class="option-spacer"
                      style={{ height: `${props.windowing.paddingBottom}px` }}
                    >
                      <td colSpan={10} />
                    </tr>
                  </Show>
                </tbody>
              </table>
            </div>

            <table class="option-table option-strike-table" style={{ width: "66px" }} aria-label="行权价">
              <colgroup>
                <col style={{ width: "66px" }} />
              </colgroup>
              <tbody>
                <Show when={props.windowing.paddingTop > 0}>
                  <tr class="option-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
                    <td />
                  </tr>
                </Show>
                <For each={props.visibleRows}>
                  {(row) => (
                    <tr
                      class={props.optionRowClass(row)}
                      onPointerEnter={() => props.onHoverStrike(row.strike)}
                    >
                      <td class="strike-cell mono">{row.strike}</td>
                    </tr>
                  )}
                </For>
                <Show when={props.windowing.paddingBottom > 0}>
                  <tr class="option-spacer" style={{ height: `${props.windowing.paddingBottom}px` }}>
                    <td />
                  </tr>
                </Show>
              </tbody>
            </table>

            <div
              ref={props.setPutWing}
              class="option-wing option-wing-put"
              onScroll={(event) => props.onWingScroll("put", event)}
              onWheel={props.onWingWheel}
            >
              <table
                class="option-table option-wing-table"
                style={{ width: "100%", "min-width": `${WING_TABLE_WIDTH}px` }}
                aria-label="认沽期权报价"
              >
                {wingColGroup(WING_COLUMNS)}
                <tbody>
                  <Show when={props.windowing.paddingTop > 0}>
                    <tr class="option-spacer" style={{ height: `${props.windowing.paddingTop}px` }}>
                      <td colSpan={10} />
                    </tr>
                  </Show>
                  <For each={props.visibleRows}>
                    {(row) => (
                      <tr
                        class={props.optionRowClass(row)}
                        onPointerEnter={() => props.onHoverStrike(row.strike)}
                        onClick={() => props.onFocusOption(row.put)}
                      >
                        <For each={WING_COLUMNS}>
                          {(column) => props.wingColumnCell(row.put, "put", column)}
                        </For>
                      </tr>
                    )}
                  </For>
                  <Show when={props.windowing.paddingBottom > 0}>
                    <tr
                      class="option-spacer"
                      style={{ height: `${props.windowing.paddingBottom}px` }}
                    >
                      <td colSpan={10} />
                    </tr>
                  </Show>
                </tbody>
              </table>
            </div>
          </div>
          <Show when={props.rows.length === 0}>
            <div class="empty-state option-empty">没有可用期权链</div>
          </Show>
        </div>

        <Show when={props.wingRange > 1}>
          <div class="option-wing-scrollbar">
            <span>内侧</span>
            <input
              type="range"
              min="0"
              max={props.wingRange}
              step="1"
              value={props.wingShift}
              aria-label="展开或收起T型报价外侧列"
              title="向右拖动，两侧同时展开外侧列"
              onInput={(event) => props.onWingShift(Number(event.currentTarget.value))}
            />
            <span>外侧</span>
          </div>
        </Show>
      </div>

      <div class="panel payoff-panel">
        <div class="panel-heading">
          <div>
            <span class="eyebrow">PAYOFF</span>
            <h2>组合到期损益</h2>
          </div>
          <span class="muted">{props.selectedCount} 个合约</span>
        </div>
        <Show
          when={props.selectedCount > 0}
          fallback={<div class="empty-state">在 T 型报价中勾选期权以生成曲线</div>}
        >
          <PayoffChart
            legs={props.payoffLegs}
            spot={props.payoffSpot}
            defaultIv={props.payoffDefaultIv}
            defaultDays={props.payoffDays}
            resetKey={props.payoffKey}
            onRemove={props.onRemovePayoff}
          />
        </Show>
      </div>
    </div>
  );
}
