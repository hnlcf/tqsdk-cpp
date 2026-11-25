import { For, Show, createEffect, createMemo, createSignal } from "solid-js";
import type {
  AccountSnapshot,
  OrderSnapshot,
  PositionSnapshot,
  Quote,
  TradeSnapshot,
} from "../api/client";
import { formatMoney } from "../lib/format";
import {
  readOrderSort,
  readPositionColumns,
  readPositionSort,
  readTradeSort,
  resetPositionColumns,
  saveOrderSort,
  savePositionColumns,
  savePositionSort,
  saveTradeSort,
  type OrderSort,
  type OrderSortKey,
  type PositionColumnId,
  type PositionColumnPreference,
  type TradeSort,
  type TradeSortKey,
} from "../lib/tablePreferences";
import { virtualWindow } from "../lib/virtual";
import PositionColumnSettings from "./PositionColumnSettings";
import TradingOperationDialog, { type TradingOperation } from "./TradingOperationDialog";
import {
  defaultOrderSortDirection,
  defaultTradeSortDirection,
  sortOrderRows,
  sortTradeRows,
} from "./trading/blotterSort";
import OrdersTable from "./trading/OrdersTable";
import PositionsTable from "./trading/PositionsTable";
import TradesTable from "./trading/TradesTable";
import {
  buildPositionRows,
  defaultPositionSortDirection,
  sortPositionRows,
  type PositionRow,
  type PositionSort,
} from "./trading/positionRows";

export { buildPositionRows } from "./trading/positionRows";
export type { PositionRow } from "./trading/positionRows";

type Tab = "positions" | "orders" | "trades";

interface Props {
  account?: AccountSnapshot;
  positions: Record<string, PositionSnapshot>;
  quotes: Record<string, Quote>;
  orders: Record<string, OrderSnapshot>;
  trades: Record<string, TradeSnapshot>;
  selected: string;
  ready: boolean;
  density?: "standard" | "compact";
  onCancel: (orderId: string) => Promise<void>;
  onCancelAll?: () => Promise<void>;
  onFlatten?: (symbol?: string) => Promise<void>;
  onReverse?: (symbol: string) => Promise<void>;
  onRoll?: (fromSymbol: string, toSymbol: string, volume: number) => Promise<void>;
  onSelect: (symbol: string) => void;
}

export default function TradingTables(props: Props) {
  const [tab, setTab] = createSignal<Tab>("positions");
  const [quoteRevision, setQuoteRevision] = createSignal(0);
  const positionRowHeight = () => (props.density === "compact" ? 24 : 32);
  const blotterRowHeight = () => (props.density === "compact" ? 23 : 30);
  const [operation, setOperation] = createSignal<TradingOperation>();
  const [positionColumns, setPositionColumns] = createSignal<PositionColumnPreference[]>(readPositionColumns());
  const [positionSort, setPositionSort] = createSignal<PositionSort>(readPositionSort());
  const [orderSort, setOrderSort] = createSignal<OrderSort>(readOrderSort());
  const [tradeSort, setTradeSort] = createSignal<TradeSort>(readTradeSort());
  const [columnsOpen, setColumnsOpen] = createSignal(false);
  const [scrollState, setScrollState] = createSignal<
    Record<Tab, { top: number; height: number }>
  >({
    positions: { top: 0, height: 260 },
    orders: { top: 0, height: 260 },
    trades: { top: 0, height: 260 },
  });

  createEffect(() => savePositionColumns(positionColumns()));
  createEffect(() => savePositionSort(positionSort()));
  createEffect(() => saveOrderSort(orderSort()));
  createEffect(() => saveTradeSort(tradeSort()));
  const visiblePositionColumns = createMemo(() => positionColumns().filter((column) => column.visible));
  const positionColSpan = createMemo(() => visiblePositionColumns().length + 1);
  const positionTableWidth = createMemo(
    () => visiblePositionColumns().reduce((sum, column) => sum + column.width, 0) + 120,
  );

  function togglePositionColumn(id: PositionColumnId) {
    setPositionColumns((columns) => {
      const target = columns.find((column) => column.id === id);
      if (!target) return columns;
      if (target.visible && columns.filter((column) => column.visible).length === 1) {
        return columns;
      }
      return columns.map((column) =>
        column.id === id ? { ...column, visible: !column.visible } : column,
      );
    });
  }

  function togglePositionSort(id: PositionColumnId) {
    setPositionSort((current) =>
      current.id === id
        ? { id, direction: current.direction === "asc" ? "desc" : "asc" }
        : { id, direction: defaultPositionSortDirection(id) },
    );
  }

  function toggleOrderSort(id: OrderSortKey) {
    setOrderSort((current) =>
      current.id === id
        ? { id, direction: current.direction === "asc" ? "desc" : "asc" }
        : { id, direction: defaultOrderSortDirection(id) },
    );
  }

  function toggleTradeSort(id: TradeSortKey) {
    setTradeSort((current) =>
      current.id === id
        ? { id, direction: current.direction === "asc" ? "desc" : "asc" }
        : { id, direction: defaultTradeSortDirection(id) },
    );
  }

  function movePositionColumn(id: PositionColumnId, direction: -1 | 1) {
    setPositionColumns((columns) => {
      const index = columns.findIndex((column) => column.id === id);
      const next = index + direction;
      if (index < 0 || next < 0 || next >= columns.length) return columns;
      const copy = [...columns];
      [copy[index], copy[next]] = [copy[next], copy[index]];
      return copy;
    });
  }

  function updatePositionWidth(id: PositionColumnId, width: number) {
    setPositionColumns((columns) =>
      columns.map((column) =>
        column.id === id ? { ...column, width: Math.max(48, Math.min(320, Math.round(width))) } : column,
      ),
    );
  }

  // Keep the merged table tied to quote changes explicitly. Without this
  // revision hook a long-lived For row can keep the price snapshot from the
  // previous position poll on some Solid runtimes.
  createEffect(() => {
    props.quotes;
    setQuoteRevision((value) => value + 1);
  });

  const positionRows = createMemo(() => {
    quoteRevision();
    return sortPositionRows(
      buildPositionRows(props.positions, props.quotes, props.account),
      positionSort(),
    );
  });
  const orderRows = createMemo(() =>
    sortOrderRows(Object.values(props.orders), orderSort()),
  );
  const tradeRows = createMemo(() =>
    sortTradeRows(Object.values(props.trades), tradeSort()),
  );
  const activeOrders = createMemo(() => orderRows().filter((row) => !row.is_dead).length);

  function updateScroll(tab: Tab, event: Event & { currentTarget: HTMLDivElement }) {
    const target = event.currentTarget;
    setScrollState((previous) => ({
      ...previous,
      [tab]: { top: target.scrollTop, height: target.clientHeight || 260 },
    }));
  }

  const positionWindow = createMemo(() =>
    virtualWindow(
      positionRows().length,
      scrollState().positions.top,
      scrollState().positions.height,
      positionRowHeight(),
    ),
  );
  const visiblePositions = createMemo(() => {
    const window = positionWindow();
    return positionRows().slice(window.start, window.end);
  });
  const orderWindow = createMemo(() =>
    virtualWindow(
      orderRows().length,
      scrollState().orders.top,
      scrollState().orders.height,
      blotterRowHeight(),
    ),
  );
  const visibleOrders = createMemo(() => {
    const window = orderWindow();
    return orderRows().slice(window.start, window.end);
  });
  const tradeWindow = createMemo(() =>
    virtualWindow(
      tradeRows().length,
      scrollState().trades.top,
      scrollState().trades.height,
      blotterRowHeight(),
    ),
  );
  const visibleTrades = createMemo(() => {
    const window = tradeWindow();
    return tradeRows().slice(window.start, window.end);
  });

  function openReverse(row: PositionRow) {
    setOperation({ kind: "reverse", symbol: row.symbol, direction: row.direction, total: row.total });
  }

  function openRoll(row: PositionRow) {
    setOperation({ kind: "roll", symbol: row.symbol, total: row.total });
  }

  function openFlatten() {
    setOperation({ kind: "flatten" });
  }

  function openCancelAll() {
    setOperation({ kind: "cancelAll" });
  }

  async function executeOperation(
    current: TradingOperation,
    roll?: { target: string; volume: number },
  ) {
    switch (current.kind) {
      case "reverse":
        await props.onReverse?.(current.symbol);
        break;
      case "roll":
        if (roll) await props.onRoll?.(current.symbol, roll.target, roll.volume);
        break;
      case "flatten":
        await props.onFlatten?.();
        break;
      case "cancelAll":
        await props.onCancelAll?.();
        break;
    }
  }

  return (
    <section class="trading-section">
      <div class="account-cards">
        <div class="account-card">
          <small>账户权益</small>
          <strong>{formatMoney(props.account?.balance)}</strong>
        </div>
        <div class="account-card">
          <small>可用资金</small>
          <strong>{formatMoney(props.account?.available)}</strong>
        </div>
        <div class="account-card">
          <small>占用保证金</small>
          <strong>{formatMoney(props.account?.margin)}</strong>
        </div>
        <div
          class={`account-card ${(props.account?.float_profit ?? 0) >= 0 ? "positive" : "negative"}`}
        >
          <small>浮动盈亏</small>
          <strong>{formatMoney(props.account?.float_profit)}</strong>
        </div>
        <div class="account-card">
          <small>风险度</small>
          <strong>
            {typeof props.account?.risk_ratio === "number"
              ? `${(props.account.risk_ratio * 100).toFixed(2)}%`
              : "—"}
          </strong>
        </div>
      </div>

      <div class="panel table-panel trading-tables">
        <div class="table-tabs">
          <button
            type="button"
            class={tab() === "positions" ? "active" : ""}
            onClick={() => setTab("positions")}
          >
            持仓 <span>{positionRows().length}</span>
          </button>
          <button
            type="button"
            class={tab() === "orders" ? "active" : ""}
            onClick={() => setTab("orders")}
          >
            委托 <span>{activeOrders()}</span>
          </button>
          <button
            type="button"
            class={tab() === "trades" ? "active" : ""}
            onClick={() => setTab("trades")}
          >
            成交 <span>{tradeRows().length}</span>
          </button>
          <button
            type="button"
            class="table-action column-settings-trigger"
            aria-expanded={columnsOpen()}
            onClick={() => setColumnsOpen((open) => !open)}
          >
            列 {visiblePositionColumns().length}
          </button>
          <span class={`source-badge ${props.ready ? "live" : ""}`}>
            {props.ready ? "TRADING" : "READONLY"}
          </span>
          <Show when={props.ready}>
            <div class="table-actions">
              <Show when={props.onCancelAll}>
                <button type="button" class="table-action" onClick={openCancelAll}>
                  全撤
                </button>
              </Show>
              <Show when={props.onFlatten}>
                <button type="button" class="table-action danger" onClick={openFlatten}>
                  一键平仓
                </button>
              </Show>
            </div>
          </Show>
        </div>

        <Show when={tab() === "positions"}>
          <div class="table-scroll" onScroll={(event) => updateScroll("positions", event)}>
            <PositionsTable
              rows={visiblePositions()}
              columns={visiblePositionColumns()}
              colSpan={positionColSpan()}
              tableWidth={positionTableWidth()}
              windowing={positionWindow()}
              selected={props.selected}
              ready={props.ready}
              sort={positionSort()}
              onSort={togglePositionSort}
              onSelect={props.onSelect}
              onReverse={props.onReverse ? openReverse : undefined}
              onRoll={props.onRoll ? openRoll : undefined}
            />
            <Show when={positionRows().length === 0}>
              <div class="empty-state">当前没有持仓</div>
            </Show>
          </div>
        </Show>

        <Show when={tab() === "orders"}>
          <div class="table-scroll" onScroll={(event) => updateScroll("orders", event)}>
            <OrdersTable
              rows={visibleOrders()}
              windowing={orderWindow()}
              sort={orderSort()}
              onSort={toggleOrderSort}
              onCancel={(orderId) => void props.onCancel(orderId)}
            />
            <Show when={orderRows().length === 0}>
              <div class="empty-state">当前没有委托</div>
            </Show>
          </div>
        </Show>

        <Show when={tab() === "trades"}>
          <div class="table-scroll" onScroll={(event) => updateScroll("trades", event)}>
            <TradesTable
              rows={visibleTrades()}
              windowing={tradeWindow()}
              sort={tradeSort()}
              onSort={toggleTradeSort}
            />
            <Show when={tradeRows().length === 0}>
              <div class="empty-state">当前没有成交</div>
            </Show>
          </div>
        </Show>
      </div>

      <Show when={columnsOpen()}>
        <PositionColumnSettings
          columns={positionColumns()}
          onClose={() => setColumnsOpen(false)}
          onReset={() => setPositionColumns(resetPositionColumns())}
          onToggle={togglePositionColumn}
          onMove={movePositionColumn}
          onWidth={updatePositionWidth}
        />
      </Show>

      <TradingOperationDialog
        operation={operation()}
        onClose={() => setOperation(undefined)}
        onExecute={executeOperation}
      />
    </section>
  );
}
