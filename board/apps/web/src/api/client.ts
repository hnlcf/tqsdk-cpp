import { apiBase, authHeaders, requestJson } from "./http";
import type {
  AccountSnapshot,
  AccountsResponse,
  AlgoName,
  AlgoTaskRequest,
  AlgoTaskSnapshot,
  CatalogInstrument,
  CatalogStatus,
  InsertOrderRequest,
  InstrumentMeta,
  KlineAdjust,
  KlinePageOptions,
  KlineResponse,
  OptionAnalytics,
  OptionChain,
  OptionProduct,
  OptionSurface,
  OrderSnapshot,
  PortfolioResponse,
  PositionSnapshot,
  PreInsertCheck,
  Quote,
  ReadyState,
  TickCacheStatus,
  TradeSnapshot,
  TradingSnapshot,
} from "./types";

export { API_BASE, apiBase, apiToken, configureApi } from "./http";
export { createMarketStream } from "./marketStream";
export * from "./types";

export async function getReadyz(signal?: AbortSignal): Promise<ReadyState> {
  const response = await fetch(`${apiBase()}/readyz`, {
    signal,
    headers: { Accept: "application/json", ...authHeaders() },
  });
  const text = await response.text();
  if (text) {
    try {
      return JSON.parse(text) as ReadyState;
    } catch {
      // fall through to a useful error
    }
  }
  if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
  return { ready: false };
}

export function getMetrics(signal?: AbortSignal) {
  return requestJson<Record<string, unknown>>("/metrics", { signal });
}

export function getAccounts(signal?: AbortSignal) {
  return requestJson<AccountsResponse>("/accounts", { signal });
}

export function getTickCacheStatus(signal?: AbortSignal) {
  return requestJson<TickCacheStatus>("/tick-cache/status", { signal });
}

export function getKlineCacheStatus(signal?: AbortSignal) {
  return requestJson<Record<string, unknown>>("/kline-cache/status", { signal });
}

export function getCatalogStatus(signal?: AbortSignal) {
  return requestJson<CatalogStatus>("/catalog/status", { signal });
}

export function getInstruments(
  params: {
    classes?: string;
    exchange?: string;
    product?: string;
    q?: string;
    underlying?: string;
    limit?: number;
    offset?: number;
  } = {},
  signal?: AbortSignal,
) {
  const query = new URLSearchParams();
  if (params.classes) query.set("classes", params.classes);
  if (params.exchange) query.set("exchange", params.exchange);
  if (params.product) query.set("product", params.product);
  if (params.q) query.set("q", params.q);
  if (params.underlying) query.set("underlying", params.underlying);
  query.set("limit", String(params.limit ?? 2000));
  if (params.offset) query.set("offset", String(params.offset));
  return requestJson<{ instruments: InstrumentMeta[]; count: number; catalog: CatalogStatus }>(
    `/catalog/instruments?${query.toString()}`,
    { signal },
  );
}

export function getInstrument(instrumentId: string, signal?: AbortSignal) {
  return requestJson<CatalogInstrument>(
    `/catalog/instruments/${encodeURIComponent(instrumentId)}`,
    { signal },
  );
}

export function getOptionProducts(signal?: AbortSignal) {
  return requestJson<{ products: OptionProduct[]; catalog: CatalogStatus }>(
    "/catalog/options/products",
    { signal },
  );
}

export function getOptionChain(underlying: string, signal?: AbortSignal) {
  return requestJson<OptionChain>(
    `/catalog/option-chain/${encodeURIComponent(underlying)}`,
    { signal },
  );
}

export async function getOptionSurface(
  underlying: string,
  params: {
    spot?: number;
    rate?: number;
    dividend?: number;
    vol?: number;
    model?: "european" | "american";
    steps?: number;
  } = {},
  signal?: AbortSignal,
): Promise<OptionSurface> {
  const query = new URLSearchParams();
  if (params.spot !== undefined && Number.isFinite(params.spot)) {
    query.set("spot", String(params.spot));
  }
  if (params.rate !== undefined) query.set("rate", String(params.rate));
  if (params.dividend !== undefined) query.set("dividend", String(params.dividend));
  if (params.vol !== undefined) query.set("vol", String(params.vol));
  if (params.model) query.set("model", params.model);
  if (params.steps !== undefined) query.set("steps", String(params.steps));
  const suffix = query.toString() ? `?${query.toString()}` : "";
  return requestJson<OptionSurface>(
    `/option/surface/${encodeURIComponent(underlying)}${suffix}`,
    { signal },
  );
}

export async function getOptionAnalytics(
  underlying: string,
  params: {
    spot?: number;
    rate?: number;
    dividend?: number;
    vol?: number;
    window?: number;
    model?: "european" | "american";
    steps?: number;
  } = {},
  signal?: AbortSignal,
): Promise<OptionAnalytics> {
  const query = new URLSearchParams();
  if (params.spot !== undefined && Number.isFinite(params.spot)) {
    query.set("spot", String(params.spot));
  }
  if (params.rate !== undefined) query.set("rate", String(params.rate));
  if (params.dividend !== undefined) query.set("dividend", String(params.dividend));
  if (params.vol !== undefined) query.set("vol", String(params.vol));
  if (params.window !== undefined) query.set("window", String(params.window));
  if (params.model) query.set("model", params.model);
  if (params.steps !== undefined) query.set("steps", String(params.steps));
  const suffix = query.toString() ? `?${query.toString()}` : "";
  return requestJson<OptionAnalytics>(
    `/option/analytics/${encodeURIComponent(underlying)}${suffix}`,
    { signal },
  );
}

export function getQuote(symbol: string, signal?: AbortSignal) {
  return requestJson<Quote>(`/quote/${encodeURIComponent(symbol)}`, { signal });
}

export function getQuotes(symbols: string[], signal?: AbortSignal) {
  const query = new URLSearchParams({ symbols: symbols.join(",") });
  return requestJson<{ quotes: Record<string, Quote> }>(`/quotes?${query.toString()}`, {
    signal,
  });
}

export function getKline(
  symbol: string,
  durationNs: number,
  adjust: KlineAdjust = "none",
  signal?: AbortSignal,
  page: KlinePageOptions = {},
) {
  const query = new URLSearchParams();
  if (adjust !== "none") query.set("adjust", adjust);
  if (page.before && page.before > 0) query.set("before", String(page.before));
  if (page.limit && page.limit > 0) query.set("limit", String(page.limit));
  if (page.width && page.width > 0) query.set("width", String(page.width));
  const suffix = query.size > 0 ? `?${query.toString()}` : "";
  return requestJson<KlineResponse>(
    `/kline/${encodeURIComponent(symbol)}/${durationNs}${suffix}`,
    { signal },
  );
}

function accountPath(path: string, account?: string): string {
  if (!account) return path;
  return `${path}${path.includes("?") ? "&" : "?"}account=${encodeURIComponent(account)}`;
}

export function getAccount(signal?: AbortSignal, account?: string) {
  return requestJson<AccountSnapshot>(accountPath("/account", account), { signal });
}

export function getTradingSnapshot(signal?: AbortSignal, account?: string) {
  return requestJson<TradingSnapshot>(accountPath("/trading-snapshot", account), { signal });
}

export function getPositions(signal?: AbortSignal, account?: string) {
  return requestJson<{ positions: Record<string, PositionSnapshot> }>(
    accountPath("/positions", account),
    { signal },
  );
}

export function getOrders(signal?: AbortSignal, account?: string) {
  return requestJson<{ orders: Record<string, OrderSnapshot> }>(accountPath("/orders", account), {
    signal,
  });
}

export function getTrades(signal?: AbortSignal, account?: string) {
  return requestJson<{ trades: Record<string, TradeSnapshot> }>(accountPath("/trades", account), {
    signal,
  });
}

export async function insertOrder(body: InsertOrderRequest, account?: string) {
  return requestJson<{ success?: boolean; order_id?: string; error?: string }>(
    accountPath("/order", account),
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    },
  );
}

export async function createAlgoTask(body: AlgoTaskRequest, account?: string) {
  return requestJson<{
    success?: boolean;
    task_id?: string;
    account?: string;
    algo?: AlgoName;
    snapshot?: AlgoTaskSnapshot;
    error?: string;
  }>(accountPath("/algo", account), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

export async function listAlgoTasks(account?: string) {
  return requestJson<{ account: string; algos: AlgoTaskSnapshot[] }>(
    accountPath("/algos", account),
  );
}

export async function cancelAlgoTask(taskId: string, account?: string) {
  return requestJson<{ success?: boolean; task_id?: string; error?: string }>(
    accountPath(`/algo/${encodeURIComponent(taskId)}`, account),
    { method: "DELETE" },
  );
}

export async function cancelOrder(orderId: string, account?: string) {
  return requestJson<{ success?: boolean; order_id?: string; error?: string }>(
    accountPath(`/order/${encodeURIComponent(orderId)}`, account),
    { method: "DELETE" },
  );
}

export async function cancelAllOrders(account?: string) {
  return requestJson<{ success?: boolean; order_ids?: string[]; errors?: string[] }>(
    accountPath("/orders/cancel-all", account),
    { method: "POST" },
  );
}

export async function flattenPositions(symbol?: string, account?: string) {
  return requestJson<{ success?: boolean; order_ids?: string[]; errors?: string[] }>(
    accountPath("/positions/flatten", account),
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ symbol: symbol ?? "" }),
    },
  );
}

export async function rollPosition(
  fromSymbol: string,
  toSymbol: string,
  volume: number,
  account?: string,
) {
  return requestJson<{ success?: boolean; order_ids?: string[]; errors?: string[] }>(
    accountPath("/positions/roll", account),
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ from_symbol: fromSymbol, to_symbol: toSymbol, volume }),
    },
  );
}

export async function reversePosition(symbol: string, account?: string) {
  return requestJson<{ success?: boolean; order_ids?: string[]; errors?: string[] }>(
    accountPath("/positions/reverse", account),
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ symbol }),
    },
  );
}

export async function preInsertOrder(body: InsertOrderRequest, account?: string) {
  return requestJson<PreInsertCheck>(accountPath("/pre-insert", account), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

export async function getPortfolio() {
  return requestJson<PortfolioResponse>("/portfolio");
}
