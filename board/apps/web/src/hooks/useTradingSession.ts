import {
  batch,
  createEffect,
  createMemo,
  createSignal,
  onCleanup,
  onMount,
  untrack,
  type Accessor,
} from "solid-js";
import {
  cancelAllOrders as cancelAllOrdersApi,
  cancelOrder as cancelOrderApi,
  flattenPositions as flattenPositionsApi,
  getAccounts,
  getInstrument,
  getPortfolio,
  getReadyz,
  getTradingSnapshot,
  insertOrder,
  preInsertOrder,
  reversePosition as reversePositionApi,
  rollPosition as rollPositionApi,
  type AccountSnapshot,
  type AccountsResponse,
  type CatalogInstrument,
  type InsertOrderRequest,
  type OrderSnapshot,
  type PortfolioResponse,
  type PositionSnapshot,
  type PreInsertCheck,
  type ReadyState,
  type TradeData,
  type TradeSnapshot,
} from "../api/client";
import type { TicketOrder } from "../components/OrderTicketPanel";
import { mergeTradeData } from "../lib/tradingData";

type StreamStatus = "connecting" | "online" | "offline";

interface Options {
  account: Accessor<string>;
  setAccount: (account: string) => void;
  symbol: Accessor<string>;
  streamStatus: Accessor<StreamStatus>;
  notify: (message: string) => void;
  onOrderError?: (message: string) => void;
}

/**
 * Owns REST trading snapshots, account discovery/polling and order actions.
 * WebSocket diffs are fed through applyTradeData so REST recovery and live data
 * share the same merge semantics.
 */
export function useTradingSession(options: Options) {
  const [ready, setReady] = createSignal<ReadyState>();
  const [accounts, setAccounts] = createSignal<AccountsResponse>();
  const [account, setAccount] = createSignal<AccountSnapshot>();
  const [positions, setPositions] = createSignal<Record<string, PositionSnapshot>>({});
  const [orders, setOrders] = createSignal<Record<string, OrderSnapshot>>({});
  const [trades, setTrades] = createSignal<Record<string, TradeSnapshot>>({});
  const [portfolio, setPortfolio] = createSignal<PortfolioResponse>();
  const [pendingOrderIds, setPendingOrderIds] = createSignal<string[]>([]);
  const pendingOrderTimers = new Map<string, number>();
  let snapshotLoaded = false;
  let refreshInFlight = false;

  const defaultAccountId = createMemo(() => accounts()?.default ?? "default");
  const isDefaultAccount = createMemo(() => options.account() === defaultAccountId());
  const selectedAccountInfo = createMemo(() =>
    accounts()?.accounts.find((item) => item.account_id === options.account()),
  );
  const tradingReady = createMemo(
    () =>
      Boolean(ready()?.ready) &&
      options.streamStatus() === "online" &&
      (isDefaultAccount() || Boolean(selectedAccountInfo()?.ready)),
  );

  function orderRequest(order: TicketOrder): InsertOrderRequest {
    const symbol = options.symbol();
    return {
      instrument_id: symbol,
      exchange_id: symbol.split(".")[0],
      direction: order.side,
      offset: order.offset,
      price_type: order.priceType,
      limit_price: order.priceType === "LIMIT" ? order.price : 0,
      time_cond: order.priceType === "LIMIT" && order.advanced === "NONE" ? "GFD" : "IOC",
      volume_cond: order.advanced === "FOK" ? "ALL" : order.volumeCond,
      min_volume: order.volumeCond === "MIN" ? order.minVolume : 0,
      advanced: order.advanced,
      volume: order.volume,
    };
  }

  function applyTradeData(data: TradeData, snapshot: boolean) {
    const next = mergeTradeData(
      { account: account(), positions: positions(), orders: orders(), trades: trades() },
      data,
      snapshot,
    );
    batch(() => {
      setAccount(next.account);
      setPositions(next.positions);
      setOrders(next.orders);
      setTrades(next.trades);
    });
  }

  async function refreshReady() {
    try {
      setReady(await getReadyz());
    } catch {
      setReady(undefined);
    }
  }

  async function loadAccounts() {
    try {
      const data = await getAccounts();
      setAccounts(data);
      const ids = data.accounts.map((item) => item.account_id);
      if (!ids.includes(options.account())) {
        options.setAccount(data.default || ids[0] || "default");
      }
    } catch {
      // Keep the last known account list; health polling will retry.
    }
  }

  async function loadSnapshot(accountId = options.account()) {
    try {
      applyTradeData(await getTradingSnapshot(undefined, accountId), true);
      snapshotLoaded = true;
    } catch {
      snapshotLoaded = false;
    }
  }

  async function refreshSnapshot() {
    // Once a WS snapshot/diff stream is online, letting a slightly older REST
    // snapshot replace it can make prices/tables visibly jump. Use REST as the
    // initial/reconnect fallback; WS owns live reconciliation.
    if (refreshInFlight || !tradingReady() || (options.streamStatus() === "online" && snapshotLoaded)) {
      return;
    }
    refreshInFlight = true;
    try {
      applyTradeData(await getTradingSnapshot(undefined, options.account()), true);
      snapshotLoaded = true;
    } catch {
      // Keep the last WS snapshot; the next poll/reconnect will resync.
    } finally {
      refreshInFlight = false;
    }
  }

  function clearPendingOrder(id: string) {
    const timer = pendingOrderTimers.get(id);
    if (timer !== undefined) {
      window.clearTimeout(timer);
      pendingOrderTimers.delete(id);
    }
    setPendingOrderIds((previous) => previous.filter((item) => item !== id));
  }

  function trackPendingOrder(id: string) {
    if (!id) return;
    setPendingOrderIds((previous) => (previous.includes(id) ? previous : [...previous, id]));
    if (pendingOrderTimers.has(id)) return;
    pendingOrderTimers.set(
      id,
      window.setTimeout(() => clearPendingOrder(id), 60_000),
    );
  }

  async function submitTicket(order: TicketOrder): Promise<string> {
    if (!tradingReady()) throw new Error("交易网关未就绪");
    if (order.priceType === "LIMIT" && (!Number.isFinite(order.price) || order.price <= 0)) {
      throw new Error("请输入有效限价");
    }
    const result = await insertOrder(orderRequest(order), options.account());
    if (!result.success) throw new Error(result.error || "报单失败");
    if (result.order_id) trackPendingOrder(result.order_id);
    void refreshReady();
    return result.order_id ? `已提交 ${result.order_id}` : "已提交";
  }

  async function cancelLiveOrder(orderId: string) {
    try {
      const result = await cancelOrderApi(orderId, options.account());
      options.notify(result.success ? `撤单已提交 ${orderId}` : result.error || "撤单失败");
    } catch (error) {
      options.notify(error instanceof Error ? error.message : String(error));
    }
  }

  async function preflightTicket(order: TicketOrder): Promise<PreInsertCheck> {
    if (!tradingReady()) throw new Error("交易网关未就绪");
    return preInsertOrder(orderRequest(order), options.account());
  }

  async function refreshPortfolio() {
    try {
      setPortfolio(await getPortfolio());
    } catch {
      // Multi-account portfolio is optional; keep the last known value.
    }
  }

  async function cancelAllOrders() {
    try {
      const result = await cancelAllOrdersApi(options.account());
      options.notify(
        result.success
          ? `全撤已提交：${result.order_ids?.length ?? 0} 笔`
          : result.errors?.join("；") || "全撤失败",
      );
      await refreshSnapshot();
      await refreshPortfolio();
    } catch (error) {
      options.notify(error instanceof Error ? error.message : String(error));
    }
  }

  async function flattenPositions(symbol?: string) {
    try {
      const result = await flattenPositionsApi(symbol, options.account());
      options.notify(
        result.success
          ? `平仓已提交：${result.order_ids?.length ?? 0} 笔`
          : result.errors?.join("；") || "平仓失败",
      );
      await refreshSnapshot();
      await refreshPortfolio();
    } catch (error) {
      options.notify(error instanceof Error ? error.message : String(error));
    }
  }

  async function reversePosition(symbol: string) {
    try {
      const result = await reversePositionApi(symbol, options.account());
      options.notify(
        result.success
          ? `反手已提交：${result.order_ids?.length ?? 0} 笔`
          : result.errors?.join("；") || "反手失败",
      );
      await refreshSnapshot();
      await refreshPortfolio();
    } catch (error) {
      options.notify(error instanceof Error ? error.message : String(error));
    }
  }

  async function rollPosition(fromSymbol: string, toSymbol: string, volume: number) {
    try {
      const result = await rollPositionApi(fromSymbol, toSymbol, volume, options.account());
      options.notify(
        result.success
          ? `移仓已提交：${result.order_ids?.length ?? 0} 笔`
          : result.errors?.join("；") || "移仓失败",
      );
      await refreshSnapshot();
      await refreshPortfolio();
    } catch (error) {
      options.notify(error instanceof Error ? error.message : String(error));
    }
  }

  createEffect(() => {
    const accountId = options.account();
    untrack(() => {
      snapshotLoaded = false;
      setAccount(undefined);
      setPositions({});
      setOrders({});
      setTrades({});
      void loadSnapshot(accountId);
    });
  });

  const catalogMeta = new Map<string, CatalogInstrument>();
  const catalogFetching = new Set<string>();
  const applyCatalog = (row: PositionSnapshot, meta: CatalogInstrument): PositionSnapshot => ({
    ...row,
    volume_multiple: meta.volume_multiple ?? row.volume_multiple,
    price_decs: row.price_decs ?? meta.price_decs ?? undefined,
    price_tick: row.price_tick ?? meta.price_tick ?? undefined,
    instrument_name: row.instrument_name || meta.name || meta.ins_name || undefined,
  });
  createEffect(() => {
    const current = positions();
    let patched: Record<string, PositionSnapshot> | null = null;
    for (const [symbol, row] of Object.entries(current)) {
      if (!row) continue;
      if (typeof row.volume_multiple === "number" && row.volume_multiple > 0) continue;
      const meta = catalogMeta.get(symbol);
      if (
        meta &&
        typeof meta.volume_multiple === "number" &&
        Number.isFinite(meta.volume_multiple) &&
        meta.volume_multiple > 0
      ) {
        patched ??= { ...current };
        patched[symbol] = applyCatalog(row, meta);
        continue;
      }
      if (meta || catalogFetching.has(symbol)) continue;
      catalogFetching.add(symbol);
      void getInstrument(symbol)
        .then((fetched) => {
          catalogFetching.delete(symbol);
          catalogMeta.set(symbol, fetched);
          const multiple = fetched.volume_multiple;
          if (typeof multiple !== "number" || !Number.isFinite(multiple) || multiple <= 0) {
            return;
          }
          setPositions((previous) => {
            const existing = previous[symbol];
            if (!existing) return previous;
            if (typeof existing.volume_multiple === "number" && existing.volume_multiple > 0) {
              return previous;
            }
            return { ...previous, [symbol]: applyCatalog(existing, fetched) };
          });
        })
        .catch(() => {
          catalogFetching.delete(symbol);
        });
    }
    if (patched) setPositions(patched);
  });

  createEffect(() => {
    const pending = pendingOrderIds();
    if (pending.length === 0) return;
    const current = orders();
    const settled: string[] = [];
    for (const id of pending) {
      const order = current[id];
      if (!order?.is_dead) continue;
      settled.push(id);
      if (order.is_error) {
        options.onOrderError?.(
          `报单失败 ${order.order_id || id}：${order.last_msg || "交易所拒绝报单"}`,
        );
      }
    }
    if (settled.length === 0) return;
    batch(() => {
      for (const id of settled) {
        const timer = pendingOrderTimers.get(id);
        if (timer !== undefined) {
          window.clearTimeout(timer);
          pendingOrderTimers.delete(id);
        }
      }
      setPendingOrderIds((previous) => previous.filter((id) => !settled.includes(id)));
    });
  });

  onCleanup(() => {
    for (const timer of pendingOrderTimers.values()) window.clearTimeout(timer);
    pendingOrderTimers.clear();
  });

  onMount(() => {
    void refreshReady();
    void loadAccounts();
    void loadSnapshot();
    void refreshPortfolio();
    const healthTimer = window.setInterval(() => {
      void refreshReady();
      void loadAccounts();
      if (!snapshotLoaded && ready()?.ready) void loadSnapshot();
    }, 3000);
    const tradingTimer = window.setInterval(() => {
      void refreshSnapshot();
      void refreshPortfolio();
    }, 5000);
    onCleanup(() => {
      window.clearInterval(healthTimer);
      window.clearInterval(tradingTimer);
    });
  });

  return {
    ready,
    accounts,
    account,
    positions,
    orders,
    trades,
    defaultAccountId,
    isDefaultAccount,
    selectedAccountInfo,
    tradingReady,
    portfolio,
    applyTradeData,
    submitTicket,
    preflightTicket,
    cancelLiveOrder,
    cancelAllOrders,
    flattenPositions,
    reversePosition,
    rollPosition,
  };
}
