import { Show } from "solid-js";
import type {
  AccountSnapshot,
  OrderSnapshot,
  PositionSnapshot,
  Quote,
  TradeSnapshot,
} from "../../api/client";
import { formatMoney } from "../../lib/format";
import OrderTicketPanel, { type TicketOrder } from "../OrderTicketPanel";
import TradingTables from "../TradingTables";

interface Props {
  open: boolean;
  height: number;
  account?: AccountSnapshot;
  positions: Record<string, PositionSnapshot>;
  quotes: Record<string, Quote>;
  orders: Record<string, OrderSnapshot>;
  trades: Record<string, TradeSnapshot>;
  selected: string;
  density: "standard" | "compact";
  ready: boolean;
  ticketSymbol: string;
  ticketQuote?: Quote;
  ticketAccount?: AccountSnapshot;
  ticketAccountId: string;
  ticketPosition?: PositionSnapshot;
  ticketDecimals: number;
  ticketPrice: number;
  ticketSideHint: "BUY" | "SELL" | "";
  onToggle: () => void;
  onResize: (event: PointerEvent) => void;
  onSelect: (symbol: string) => void;
  onCancel: (orderId: string) => Promise<void>;
  onCancelAll?: () => Promise<void>;
  onFlatten?: () => Promise<void>;
  onReverse?: (symbol: string) => Promise<void>;
  onRoll?: (fromSymbol: string, toSymbol: string, volume: number) => Promise<void>;
  onPriceChange: (price: number) => void;
  onSubmit: (order: TicketOrder) => Promise<string>;
  onPreflight?: (order: TicketOrder) => Promise<import("../../api/client").PreInsertCheck>;
  onFeedback?: (message: string, tone: "info" | "success" | "error") => void;
}

export default function BottomDesk(props: Props) {
  return (
    <section
      class={`bottom-desk ${props.open ? "" : "collapsed"}`}
      style={`--trade-desk-height:${props.height}px`}
    >
      <Show when={props.open}>
        <div
          class="panel-resizer horizontal trade-desk-resizer"
          title="拖动调整交易面板高度"
          onPointerDown={props.onResize}
        />
      </Show>
      <div class="bottom-desk-head">
        <button
          type="button"
          class="bottom-desk-toggle"
          aria-expanded={props.open}
          onClick={props.onToggle}
        >
          <span class={`panel-caret ${props.open ? "open" : ""}`} />
          <strong>交易面板</strong>
          <span>{props.open ? "收起" : "展开"}</span>
        </button>
        <span class="bottom-desk-meta">权益 {formatMoney(props.account?.balance)}</span>
      </div>
      <Show when={props.open}>
        <div class="trade-desk-body">
          <div class="trading-area">
            <TradingTables
              account={props.account}
              positions={props.positions}
              quotes={props.quotes}
              orders={props.orders}
              trades={props.trades}
              selected={props.selected}
              ready={props.ready}
              density={props.density}
              onCancel={props.onCancel}
              onCancelAll={props.onCancelAll}
              onFlatten={props.onFlatten}
              onReverse={props.onReverse}
              onRoll={props.onRoll}
              onSelect={props.onSelect}
            />
          </div>
          <div class="trade-desk-ticket">
            <OrderTicketPanel
              symbol={props.ticketSymbol}
              quote={props.ticketQuote}
              account={props.ticketAccount}
              accountId={props.ticketAccountId}
              position={props.ticketPosition}
              ready={props.ready}
              decimals={props.ticketDecimals}
              price={props.ticketPrice}
              onPriceChange={props.onPriceChange}
              sideHint={props.ticketSideHint}
              onSubmit={props.onSubmit}
              onPreflight={props.onPreflight}
              onFeedback={props.onFeedback}
            />
          </div>
        </div>
      </Show>
    </section>
  );
}
