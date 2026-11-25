import { For, Show, createSignal, onCleanup, onMount } from "solid-js";
import type { AccountSnapshot, PositionSnapshot, PreInsertCheck, Quote } from "../api/client";
import { formatMoney, formatPrice } from "../lib/format";
import { playFeedbackSound } from "../lib/feedback";
import AlgoOrderDialog from "./AlgoOrderDialog";

export type TicketSide = "BUY" | "SELL";
export type TicketOffset = "OPEN" | "CLOSE" | "CLOSETODAY" | "CLOSEYESTERDAY";
export type TicketPriceType = "LIMIT" | "BEST" | "ANY" | "FIVELEVEL";
export type TicketAdvanced = "NONE" | "FAK" | "FOK";
export type TicketVolumeCond = "ANY" | "MIN";

export interface TicketOrder {
  side: TicketSide;
  offset: TicketOffset;
  priceType: TicketPriceType;
  advanced: TicketAdvanced;
  volumeCond: TicketVolumeCond;
  minVolume: number;
  price: number;
  volume: number;
}

interface Props {
  symbol: string;
  quote?: Quote;
  account?: AccountSnapshot;
  accountId: string;
  position?: PositionSnapshot;
  ready: boolean;
  decimals: number;
  price: number;
  sideHint?: "BUY" | "SELL" | "";
  onPriceChange: (price: number) => void;
  onSubmit: (order: TicketOrder) => Promise<string>;
  onPreflight?: (order: TicketOrder) => Promise<PreInsertCheck>;
  onFeedback?: (message: string, tone: "info" | "success" | "error") => void;
}

interface TicketAction {
  side: TicketSide;
  offset: TicketOffset;
  label: string;
  hint: string;
  tone: "buy" | "sell" | "close";
}

const PRICE_TYPES: Array<{ value: TicketPriceType; label: string; hint: string }> = [
  { value: "LIMIT", label: "限价", hint: "指定价格" },
  { value: "BEST", label: "对价", hint: "买一/卖一" },
  { value: "ANY", label: "市价", hint: "市价成交" },
  { value: "FIVELEVEL", label: "五档价", hint: "最优五档" },
];

const ADVANCED: Array<{ value: TicketAdvanced; label: string }> = [
  { value: "NONE", label: "普通" },
  { value: "FAK", label: "FAK" },
  { value: "FOK", label: "FOK" },
];

const BUY_OPEN: TicketAction = {
  side: "BUY",
  offset: "OPEN",
  label: "买开",
  hint: "BUY OPEN",
  tone: "buy",
};

const SELL_OPEN: TicketAction = {
  side: "SELL",
  offset: "OPEN",
  label: "卖开",
  hint: "SELL OPEN",
  tone: "sell",
};

export default function OrderTicketPanel(props: Props) {
  const [priceType, setPriceType] = createSignal<TicketPriceType>("LIMIT");
  const [advanced, setAdvanced] = createSignal<TicketAdvanced>("NONE");
  const [volumeCond, setVolumeCond] = createSignal<TicketVolumeCond>("ANY");
  const [minVolume, setMinVolume] = createSignal(1);
  const [volume, setVolume] = createSignal(1);
  const [message, setMessage] = createSignal("设置价格与数量后，点击三键下单");
  const [busy, setBusy] = createSignal(false);
  const [preflightResult, setPreflightResult] = createSignal<PreInsertCheck>();
  const [preflightBusy, setPreflightBusy] = createSignal(false);
  const [algoOpen, setAlgoOpen] = createSignal(false);

  const tick = () => {
    const value = props.quote?.price_tick;
    return typeof value === "number" && value > 0 ? value : 1;
  };
  const isLimit = () => priceType() === "LIMIT";
  const longVolume = () => Math.max(0, props.position?.volume_long ?? 0);
  const shortVolume = () => Math.max(0, props.position?.volume_short ?? 0);

  const closeAction = (): TicketAction => {
    if (longVolume() === 0 && shortVolume() === 0) {
      return {
        side: "SELL",
        offset: "CLOSE",
        label: "平仓",
        hint: "无可平仓位",
        tone: "close",
      };
    }
    if (longVolume() >= shortVolume()) {
      return {
        side: "SELL",
        offset: "CLOSE",
        label: "平仓",
        hint: `平多 ${longVolume()} 手`,
        tone: "close",
      };
    }
    return {
      side: "BUY",
      offset: "CLOSE",
      label: "平仓",
      hint: `平空 ${shortVolume()} 手`,
      tone: "close",
    };
  };

  const actions = (): TicketAction[] => [BUY_OPEN, SELL_OPEN, closeAction()];

  const closeAvailable = (action: TicketAction) =>
    action.offset !== "CLOSE"
      ? Number.POSITIVE_INFINITY
      : action.side === "SELL"
        ? longVolume()
        : shortVolume();

  const priceHint = () =>
    priceType() === "BEST"
      ? `买一 ${formatPrice(props.quote?.bid_price1, props.decimals)} / 卖一 ${formatPrice(
          props.quote?.ask_price1,
          props.decimals,
        )}`
      : priceType() === "FIVELEVEL"
        ? "最优五档价"
        : "以对手价/市价成交";

  function stepPrice(direction: -1 | 1) {
    const next = Math.max(tick(), props.price + direction * tick());
    props.onPriceChange(Number(next.toFixed(Math.max(0, props.decimals))));
  }

  function ticketOrder(action: TicketAction): TicketOrder {
    return {
      side: action.side,
      offset: action.offset,
      priceType: priceType(),
      advanced: advanced(),
      volumeCond: volumeCond(),
      minVolume: Math.max(1, Math.floor(minVolume())),
      price: isLimit() ? props.price : 0,
      volume: Math.max(1, Math.floor(volume())),
    };
  }

  function reject(message: string) {
    setMessage(message);
    props.onFeedback?.(message, "error");
    playFeedbackSound("error");
  }

  async function submit(action: TicketAction) {
    // The first call also unlocks the shared Web Audio context from the user
    // gesture, so the later success/error cue is allowed to play.
    playFeedbackSound("click");
    if (!props.ready) {
      reject("交易网关未就绪，禁止报单");
      return;
    }
    if (isLimit() && (!Number.isFinite(props.price) || props.price <= 0)) {
      reject("请输入有效限价");
      return;
    }
    const available = closeAvailable(action);
    if (action.offset === "CLOSE" && available <= 0) {
      reject(action.side === "SELL" ? "没有可平的多头仓位" : "没有可平的空头仓位");
      return;
    }
    const qty = Math.max(1, Math.floor(volume()));
    if (action.offset === "CLOSE" && qty > available) {
      reject(`可平数量最多 ${available} 手`);
      return;
    }
    setBusy(true);
    setMessage(`提交${action.label}...`);
    try {
      const result = await props.onSubmit(ticketOrder(action));
      setMessage(result);
      props.onFeedback?.(result, "success");
      playFeedbackSound("success");
    } catch (error) {
      reject(error instanceof Error ? error.message : String(error));
    } finally {
      setBusy(false);
    }
  }

  async function preflight() {
    if (!props.onPreflight || !props.ready) {
      setMessage("交易网关未就绪，无法预检");
      return;
    }
    setPreflightBusy(true);
    setPreflightResult(undefined);
    try {
      const action = props.sideHint === "SELL" ? SELL_OPEN : BUY_OPEN;
      const result = await props.onPreflight(ticketOrder(action));
      setPreflightResult(result);
      setMessage(
        result.ok
          ? `预检通过：保证金 ${formatMoney(result.margin ?? undefined)}，可开 ${result.max_volume ?? 0} 手`
          : result.error || "预检未通过",
      );
    } catch (error) {
      setMessage(error instanceof Error ? error.message : String(error));
    } finally {
      setPreflightBusy(false);
    }
  }

  onMount(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!event.altKey || event.ctrlKey || event.metaKey || algoOpen()) return;
      const target = event.target as HTMLElement | null;
      if (target && ["INPUT", "TEXTAREA", "SELECT"].includes(target.tagName)) return;
      const key = event.key.toLowerCase();
      if (key === "b") {
        event.preventDefault();
        void submit(BUY_OPEN);
      } else if (key === "s") {
        event.preventDefault();
        void submit(SELL_OPEN);
      } else if (key === "q") {
        event.preventDefault();
        void preflight();
      } else if (/^[1-3]$/.test(key)) {
        const action = actions()[Number(key) - 1];
        if (action) {
          event.preventDefault();
          void submit(action);
        }
      }
    };
    window.addEventListener("keydown", onKeyDown);
    onCleanup(() => window.removeEventListener("keydown", onKeyDown));
  });

  return (
    <aside class="panel ticket">
      <div class="panel-heading">
        <div>
          <span class="eyebrow">ORDER ENTRY</span>
          <h2>快捷下单</h2>
        </div>
        <span class={`demo-pill ${props.ready ? "live" : ""}`}>
          {props.ready ? "READY" : "LOCKED"}
        </span>
      </div>

      <div class="ticket-meta">
        <span>
          <small>合约</small>
          <strong>{props.symbol}</strong>
        </span>
        <span>
          <small>可用资金</small>
          <strong>{formatMoney(props.account?.available)}</strong>
        </span>
        <span>
          <small>可平</small>
          <strong>
            多 {longVolume()} / 空 {shortVolume()}
          </strong>
        </span>
      </div>

      <Show when={props.sideHint}>
        <div class="ticket-side-hint">
          盘口带入：<strong>{props.sideHint === "BUY" ? "买入" : "卖出"}</strong>
          <span>点击盘口价位更新限价</span>
        </div>
      </Show>

      <div class="order-form ticket-simple-form">
        <label class="field">
          <span>价格类型</span>
          <select
            value={priceType()}
            onChange={(event) => setPriceType(event.currentTarget.value as TicketPriceType)}
          >
            <For each={PRICE_TYPES}>
              {(item) => (
                <option value={item.value}>
                  {item.label} · {item.hint}
                </option>
              )}
            </For>
          </select>
        </label>

        <div class="ticket-number-row">
          <label class="field">
            <span>价格</span>
            <Show when={isLimit()} fallback={<div class="market-price-hint">{priceHint()}</div>}>
              <div class="input-with-step">
                <button type="button" onClick={() => stepPrice(-1)}>
                  −
                </button>
                <input
                  aria-label="下单价格"
                  type="number"
                  min={tick()}
                  step={tick()}
                  value={Number.isFinite(props.price) ? props.price : ""}
                  onInput={(event) => props.onPriceChange(Number(event.currentTarget.value))}
                />
                <button type="button" onClick={() => stepPrice(1)}>
                  +
                </button>
              </div>
            </Show>
          </label>

          <label class="field">
            <span>数量</span>
            <div class="input-with-step">
              <button
                type="button"
                onClick={() => setVolume((value) => Math.max(1, value - 1))}
              >
                −
              </button>
              <input
                aria-label="下单数量"
                type="number"
                min="1"
                value={volume()}
                onInput={(event) => setVolume(Math.max(1, Number(event.currentTarget.value)))}
              />
              <button type="button" onClick={() => setVolume((value) => value + 1)}>
                +
              </button>
            </div>
          </label>
        </div>

        <div class="ticket-options-row">
          <div class="ticket-option-group">
            <span>指令</span>
            <div class="ticket-chip-row">
              <For each={ADVANCED}>
                {(item) => (
                  <button
                    type="button"
                    class={`ticket-chip ${advanced() === item.value ? "active" : ""}`}
                    aria-pressed={advanced() === item.value}
                    onClick={() => setAdvanced(item.value)}
                  >
                    {item.label}
                  </button>
                )}
              </For>
            </div>
          </div>

          <div class="ticket-option-group">
            <span>数量条件</span>
            <div class="ticket-chip-row">
              <button
                type="button"
                class={`ticket-chip ${volumeCond() === "ANY" ? "active" : ""}`}
                aria-pressed={volumeCond() === "ANY"}
                onClick={() => setVolumeCond("ANY")}
              >
                ANY
              </button>
              <button
                type="button"
                class={`ticket-chip ${volumeCond() === "MIN" ? "active" : ""}`}
                aria-pressed={volumeCond() === "MIN"}
                onClick={() => setVolumeCond("MIN")}
              >
                MIN
              </button>
              <Show when={volumeCond() === "MIN"}>
                <input
                  aria-label="最小成交手数"
                  class="ticket-min-volume"
                  type="number"
                  min="1"
                  value={minVolume()}
                  onInput={(event) =>
                    setMinVolume(Math.max(1, Number(event.currentTarget.value) || 1))
                  }
                />
              </Show>
            </div>
          </div>
        </div>
      </div>

      <div class="quick-orders three-key">
        <For each={actions()}>
          {(action) => (
            <button
              type="button"
              class={`quick-order ${action.tone}`}
              disabled={!props.ready || busy() || closeAvailable(action) <= 0}
              onClick={() => void submit(action)}
            >
              <strong>{busy() ? "提交中" : action.label}</strong>
              <small>{action.hint}</small>
            </button>
          )}
        </For>
      </div>

      <div class="ticket-footer-actions">
        <button
          type="button"
          class="ghost-button algo-entry-button"
          onClick={() => setAlgoOpen(true)}
        >
          算法下单
        </button>
        <button
          type="button"
          class="ghost-button"
          disabled={!props.ready || preflightBusy()}
          onClick={() => void preflight()}
        >
          {preflightBusy() ? "预检中" : "保证金预检"}
        </button>
      </div>

      <Show when={preflightResult()}>
        {(result) => (
          <div class={`preflight-result ${result().ok ? "positive" : "negative"}`}>
            <span>{result().ok ? "可报" : "拒绝"}</span>
            <span>保证金 {formatMoney(result().margin ?? undefined)}</span>
            <span>手续费 {formatMoney(result().commission ?? undefined)}</span>
            <span>最大 {result().max_volume ?? 0} 手</span>
          </div>
        )}
      </Show>

      <p class="ticket-message">{message()}</p>
      <p class="hotkey-hint">Alt+B 买开 · Alt+S 卖开 · Alt+1–3 三键 · Alt+Q 预检</p>
      <Show when={!props.ready}>
        <div class="ticket-lock">node /readyz 未就绪或 WebSocket 断开时禁止报单。</div>
      </Show>

      <AlgoOrderDialog
        open={algoOpen()}
        symbol={props.symbol}
        quote={props.quote}
        position={props.position}
        ready={props.ready}
        accountId={props.accountId}
        onClose={() => setAlgoOpen(false)}
      />
    </aside>
  );
}
