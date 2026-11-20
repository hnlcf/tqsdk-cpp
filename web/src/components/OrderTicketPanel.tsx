import { For, Show, createSignal, onCleanup, onMount } from "solid-js";
import type { AccountSnapshot, PositionSnapshot, PreInsertCheck, Quote } from "../api/client";
import { formatMoney, formatPrice } from "../lib/format";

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
  position?: PositionSnapshot;
  ready: boolean;
  decimals: number;
  price: number;
  sideHint?: "BUY" | "SELL" | "";
  onPriceChange: (price: number) => void;
  onSubmit: (order: TicketOrder) => Promise<string>;
  onPreflight?: (order: TicketOrder) => Promise<PreInsertCheck>;
}

const PRICE_TYPES: Array<{ value: TicketPriceType; label: string; hint: string }> = [
  { value: "LIMIT", label: "限价", hint: "指定价格" },
  { value: "BEST", label: "对价", hint: "买一/卖一" },
  { value: "ANY", label: "市价", hint: "市价成交" },
  { value: "FIVELEVEL", label: "五档价", hint: "最优五档" },
];

const ACTIONS: Array<{
  side: TicketSide;
  offset: TicketOffset;
  label: string;
  hint: string;
  tone: "buy" | "sell" | "close";
}> = [
  { side: "BUY", offset: "OPEN", label: "买开", hint: "BUY OPEN", tone: "buy" },
  { side: "SELL", offset: "OPEN", label: "卖开", hint: "SELL OPEN", tone: "sell" },
  { side: "SELL", offset: "CLOSE", label: "平多", hint: "SELL CLOSE", tone: "close" },
  { side: "BUY", offset: "CLOSE", label: "平空", hint: "BUY CLOSE", tone: "close" },
];

export default function OrderTicketPanel(props: Props) {
  const [priceType, setPriceType] = createSignal<TicketPriceType>("LIMIT");
  const [advanced, setAdvanced] = createSignal<TicketAdvanced>("NONE");
  const [volumeCond, setVolumeCond] = createSignal<TicketVolumeCond>("ANY");
  const [minVolume, setMinVolume] = createSignal(1);
  const [volume, setVolume] = createSignal(1);
  const [message, setMessage] = createSignal("设置价格与数量后，直接点快捷按钮下单");
  const [busy, setBusy] = createSignal(false);
  const [preflightAction, setPreflightAction] = createSignal(0);
  const [preflightResult, setPreflightResult] = createSignal<PreInsertCheck>();
  const [preflightBusy, setPreflightBusy] = createSignal(false);

  const tick = () => {
    const value = props.quote?.price_tick;
    return typeof value === "number" && value > 0 ? value : 1;
  };
  const isLimit = () => priceType() === "LIMIT";
  const closeAvailable = (action: (typeof ACTIONS)[number]) =>
    action.offset !== "CLOSE"
      ? Number.POSITIVE_INFINITY
      : action.side === "SELL"
        ? (props.position?.volume_long ?? 0)
        : (props.position?.volume_short ?? 0);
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

  async function submit(action: (typeof ACTIONS)[number]) {
    if (!props.ready) {
      setMessage("交易网关未就绪，禁止报单");
      return;
    }
    if (isLimit() && (!Number.isFinite(props.price) || props.price <= 0)) {
      setMessage("请输入有效限价");
      return;
    }
    const available = closeAvailable(action);
    if (action.offset === "CLOSE" && available <= 0) {
      setMessage(action.side === "SELL" ? "没有可平的多头仓位" : "没有可平的空头仓位");
      return;
    }
    const qty = Math.max(1, Math.floor(volume()));
    if (action.offset === "CLOSE" && qty > available) {
      setMessage(`可平数量最多 ${available} 手`);
      return;
    }
    setBusy(true);
    setMessage(`提交${action.label}...`);
    try {
      const result = await props.onSubmit({
        side: action.side,
        offset: action.offset,
        priceType: priceType(),
        advanced: advanced(),
        volumeCond: volumeCond(),
        minVolume: Math.max(1, Math.floor(minVolume())),
        price: isLimit() ? props.price : 0,
        volume: qty,
      });
      setMessage(result);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : String(error));
    } finally {
      setBusy(false);
    }
  }

  function ticketOrder(action: (typeof ACTIONS)[number]): TicketOrder {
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

  async function preflight() {
    if (!props.onPreflight || !props.ready) {
      setMessage("交易网关未就绪，无法预检");
      return;
    }
    setPreflightBusy(true);
    setPreflightResult(undefined);
    try {
      const result = await props.onPreflight(ticketOrder(ACTIONS[preflightAction()]));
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
      if (!event.altKey || event.ctrlKey || event.metaKey) return;
      const target = event.target as HTMLElement | null;
      if (target && ["INPUT", "TEXTAREA", "SELECT"].includes(target.tagName)) return;
      const key = event.key.toLowerCase();
      if (key === "b") {
        event.preventDefault();
        void submit(ACTIONS[0]);
      } else if (key === "s") {
        event.preventDefault();
        void submit(ACTIONS[1]);
      } else if (key === "q") {
        event.preventDefault();
        void preflight();
      } else if (/^[1-4]$/.test(key)) {
        event.preventDefault();
        void submit(ACTIONS[Number(key) - 1]);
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

      <div class="order-summary">
        <span>合约</span>
        <strong>{props.symbol}</strong>
      </div>
      <div class="order-summary">
        <span>可用资金</span>
        <strong>{formatMoney(props.account?.available)}</strong>
      </div>
      <Show when={props.position}>
        <div class="order-summary">
          <span>可平仓位</span>
          <strong>
            多 {props.position?.volume_long ?? 0} / 空 {props.position?.volume_short ?? 0}
          </strong>
        </div>
      </Show>

      <Show when={props.sideHint}>
        <div class="ticket-side-hint">
          盘口带入：<strong>{props.sideHint === "BUY" ? "买入" : "卖出"}</strong>
          <span>点击盘口价位可更新限价</span>
        </div>
      </Show>

      <div class="order-form">
        <label class="field">
          <span>价格类型</span>
          <select
            value={priceType()}
            onChange={(event) => setPriceType(event.currentTarget.value as TicketPriceType)}
          >
            <For each={PRICE_TYPES}>
              {(item) => <option value={item.value}>{item.label} · {item.hint}</option>}
            </For>
          </select>
        </label>

        <label class="field">
          <span>指令</span>
          <select
            value={advanced()}
            onChange={(event) => setAdvanced(event.currentTarget.value as TicketAdvanced)}
          >
            <option value="NONE">普通</option>
            <option value="FAK">FAK · 剩余撤销</option>
            <option value="FOK">FOK · 全成或全撤</option>
          </select>
        </label>

        <label class="field">
          <span>数量条件</span>
          <select
            value={volumeCond()}
            onChange={(event) => setVolumeCond(event.currentTarget.value as TicketVolumeCond)}
          >
            <option value="ANY">ANY · 任意数量</option>
            <option value="MIN">MIN · 最小数量</option>
          </select>
        </label>

        <Show when={volumeCond() === "MIN"}>
          <label class="field">
            <span>最小成交</span>
            <input
              type="number"
              min="1"
              value={minVolume()}
              onInput={(event) => setMinVolume(Math.max(1, Number(event.currentTarget.value)))}
            />
          </label>
        </Show>

        <label class="field">
          <span>价格</span>
          <Show
            when={isLimit()}
            fallback={<div class="market-price-hint">{priceHint()}</div>}
          >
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
            <button type="button" onClick={() => setVolume((value) => Math.max(1, value - 1))}>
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

      <Show when={props.onPreflight}>
        <div class="preflight-box">
          <div class="preflight-controls">
            <select
              aria-label="预检动作"
              value={preflightAction()}
              onChange={(event) => setPreflightAction(Number(event.currentTarget.value))}
            >
              <For each={ACTIONS}>
                {(action, index) => <option value={index()}>{action.label}预检</option>}
              </For>
            </select>
            <button type="button" class="ghost-button" disabled={!props.ready || preflightBusy()} onClick={() => void preflight()}>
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
        </div>
      </Show>

      <div class="quick-orders four-key">
        <For each={ACTIONS}>
          {(action) => (
            <button
              type="button"
              class={`quick-order ${action.tone}`}
              disabled={!props.ready || busy() || closeAvailable(action) <= 0}
              onClick={() => void submit(action)}
            >
              <strong>{busy() ? "提交中" : action.label}</strong>
              <small>
                {action.offset === "CLOSE" ? `可平 ${closeAvailable(action)} 手` : action.hint}
              </small>
            </button>
          )}
        </For>
      </div>

      <p class="ticket-message">{message()}</p>
      <p class="hotkey-hint">Alt+B 买开 · Alt+S 卖开 · Alt+1–4 快捷指令 · Alt+Q 预检</p>
      <Show when={!props.ready}>
        <div class="ticket-lock">node /readyz 未就绪或 WebSocket 断开时禁止报单。</div>
      </Show>
    </aside>
  );
}
