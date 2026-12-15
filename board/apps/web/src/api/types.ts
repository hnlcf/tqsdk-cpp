export type Json = Record<string, unknown>;

export interface InstrumentMeta {
  instrument_id: string;
  class: string;
  exchange_id: string;
  name: string;
  product: string;
  product_name: string;
  underlying_symbol: string;
  option_class: string;
  strike_price: number;
  last_price: number;
  pre_volume: number;
  open_interest: number;
  volume_multiple: number;
  price_tick: number;
  price_decs?: number;
  expire_datetime: number;
  expired: boolean;
}

/** Raw catalog record returned by `/catalog/instruments/{id}`. */
export interface CatalogInstrument {
  instrument_id: string;
  exchange_id?: string;
  name?: string;
  ins_name?: string;
  product_id?: string;
  product_short_name?: string;
  volume_multiple?: number | null;
  price_tick?: number | null;
  price_decs?: number | null;
}

export interface OptionProduct {
  exchange: string;
  product: string;
  product_name: string;
  underlying_symbol: string;
  expire_datetime: number;
  calls: number;
  puts: number;
}

export interface Quote {
  instrument_id: string;
  datetime?: string;
  last_price?: number | null;
  bid_price1?: number | null;
  ask_price1?: number | null;
  bid_price2?: number | null;
  ask_price2?: number | null;
  bid_price3?: number | null;
  ask_price3?: number | null;
  bid_price4?: number | null;
  ask_price4?: number | null;
  bid_price5?: number | null;
  ask_price5?: number | null;
  bid_volume1?: number | null;
  ask_volume1?: number | null;
  bid_volume2?: number | null;
  ask_volume2?: number | null;
  bid_volume3?: number | null;
  ask_volume3?: number | null;
  bid_volume4?: number | null;
  ask_volume4?: number | null;
  bid_volume5?: number | null;
  ask_volume5?: number | null;
  volume?: number;
  open_interest?: number | null;
  open?: number | null;
  highest?: number | null;
  lowest?: number | null;
  average?: number | null;
  pre_close?: number | null;
  pre_settlement?: number | null;
  upper_limit?: number | null;
  lower_limit?: number | null;
  price_tick?: number | null;
  price_decs?: number | null;
  volume_multiple?: number | null;
  instrument_name?: string;
}

export interface KlineBar {
  datetime: number;
  open: number;
  high: number;
  low: number;
  close: number;
  volume: number;
  open_oi?: number;
  close_oi?: number;
}

export interface OptionChainItem extends InstrumentMeta {
  quote: Quote;
}

export interface OptionChain {
  underlying: string;
  underlying_contract: InstrumentMeta;
  underlying_quote: Quote;
  expire_datetime: number;
  product: string;
  product_name: string;
  calls: OptionChainItem[];
  puts: OptionChainItem[];
}

export interface OptionGreeks {
  delta: number;
  gamma: number;
  vega: number;
  theta: number;
  rho: number;
}

export interface OptionAnalyticsRow {
  instrument_id: string;
  right: "CALL" | "PUT";
  strike: number;
  time_to_expiry: number;
  market_price: number | null;
  implied_volatility: number | null;
  price: number;
  intrinsic: number;
  time_value: number;
  greeks: OptionGreeks;
}

export interface OptionAnalytics {
  underlying: string;
  spot: number;
  expire_datetime: number;
  time_to_expiry: number;
  rate: number;
  dividend: number;
  vol: number;
  atm_strike: number;
  rows: OptionAnalyticsRow[];
}

export interface CatalogStatus {
  enabled: boolean;
  loaded: boolean;
  source: string;
  total: number;
  active: number;
  futures: number;
  options: number;
  file?: string;
  loaded_at?: number;
  url?: string;
  refresh_interval_sec?: number;
}

export interface ReadyState {
  ready: boolean;
  started?: boolean;
  closed?: boolean;
  md?: {
    present?: boolean;
    connected?: boolean;
    ready?: boolean;
  };
  td?: {
    present?: boolean;
    connected?: boolean;
    ready?: boolean;
    phase?: string;
    expected_disconnect?: boolean;
  };
}

export interface AccountSnapshot {
  balance?: number | null;
  available?: number | null;
  margin?: number | null;
  float_profit?: number | null;
  close_profit?: number | null;
  commission?: number | null;
  risk_ratio?: number | null;
  currency?: string;
}

export interface AccountInfo {
  account_id: string;
  ready: boolean;
  account: AccountSnapshot;
}

export interface AccountsResponse {
  default: string;
  accounts: AccountInfo[];
}

export interface TickCacheStatus {
  enabled: boolean;
  ready: boolean;
  writer_failed?: boolean;
  file?: string;
  max_ticks_per_series?: number;
  accepted?: number;
  written?: number;
  dropped?: number;
  pending?: number;
  flushes?: number;
  last_error?: string;
}

export interface PositionSnapshot {
  instrument_id: string;
  exchange_id?: string;
  volume_long?: number;
  volume_short?: number;
  volume_long_today?: number;
  volume_short_today?: number;
  volume_long_his?: number;
  volume_short_his?: number;
  open_price_long?: number | null;
  open_price_short?: number | null;
  open_cost_long?: number | null;
  open_cost_short?: number | null;
  position_price_long?: number | null;
  position_price_short?: number | null;
  position_cost_long?: number | null;
  position_cost_short?: number | null;
  last_price?: number | null;
  margin?: number | null;
  float_profit_long?: number | null;
  float_profit_short?: number | null;
  float_profit?: number | null;
  position_profit_long?: number | null;
  position_profit_short?: number | null;
  position_profit?: number | null;
  margin_long?: number | null;
  margin_short?: number | null;
  volume_multiple?: number | null;
  price_tick?: number | null;
  price_decs?: number | null;
  instrument_name?: string;
}

export interface OrderSnapshot {
  order_id: string;
  instrument_id: string;
  exchange_id?: string;
  direction?: string;
  offset?: string;
  status?: string;
  last_msg?: string;
  limit_price?: number | null;
  volume_orign?: number;
  volume_left?: number;
  is_dead?: boolean;
  is_error?: boolean;
  insert_date_time?: number;
  trade_price?: number | null;
}

export interface TradeSnapshot {
  trade_id: string;
  order_id?: string;
  instrument_id: string;
  exchange_id?: string;
  direction?: string;
  offset?: string;
  price?: number | null;
  volume?: number;
  trade_date_time?: number;
}

export type KlineAdjust = "none" | "forward" | "back";

export interface KlineResponse {
  symbol: string;
  duration_ns: number;
  bars: KlineBar[];
  adjust?: KlineAdjust;
  adjusted?: boolean;
  adjust_error?: string;
  adjust_warnings?: string[];
  /** 是否还有更早历史可拉取。 */
  has_more?: boolean;
  /** 下一页 before 游标（纳秒），等于本页第一根 bar 的 datetime。 */
  next_before?: number;
  source?: "stream" | "cache" | "tq" | "exhausted" | string;
  limit?: number;
}

export interface TradeData {
  account?: AccountSnapshot;
  positions?: Record<string, PositionSnapshot>;
  orders?: Record<string, OrderSnapshot>;
  trades?: Record<string, TradeSnapshot>;
}

export interface TradingSnapshot extends TradeData {
  account?: AccountSnapshot;
}

export interface MarketHandlers {
  onStatus?: (status: "connecting" | "online" | "offline") => void;
  onQuote?: (quotes: Record<string, Quote>) => void;
  onKline?: (symbol: string, durationNs: string, payload: unknown) => void;
  onTradeData?: (data: TradeData, snapshot: boolean) => void;
}

export interface OptionSurfaceRow {
  instrument_id: string;
  right: "CALL" | "PUT";
  strike: number;
  time_to_expiry: number;
  market_price: number | null;
  implied_volatility: number | null;
  price: number;
  intrinsic: number;
  time_value: number;
  greeks: OptionGreeks;
}

export interface OptionSurfaceExpiry {
  expire_datetime: number;
  time_to_expiry: number;
  atm_strike: number;
  rows: OptionSurfaceRow[];
}

export interface OptionSurface {
  underlying: string;
  spot: number;
  rate: number;
  dividend: number;
  model: "european" | "american";
  steps: number;
  expiries: OptionSurfaceExpiry[];
}

export interface KlinePageOptions {
  before?: number;
  limit?: number;
  width?: number;
}

export interface PreInsertCheck {
  ok: boolean;
  error?: string;
  price?: number | null;
  margin_per_lot?: number | null;
  margin?: number | null;
  commission?: number | null;
  available?: number | null;
  max_volume?: number;
}

export interface InsertOrderRequest {
  instrument_id: string;
  exchange_id?: string;
  direction: "BUY" | "SELL";
  offset: "OPEN" | "CLOSE" | "CLOSETODAY" | "CLOSEYESTERDAY";
  price_type: "LIMIT" | "ANY" | "BEST" | "FIVELEVEL";
  limit_price: number;
  time_cond: "GFD" | "IOC" | "FOK";
  volume_cond: "ANY" | "ALL" | "MIN";
  advanced?: "NONE" | "FAK" | "FOK";
  offset_leg2?: string;
  volume: number;
  min_volume?: number;
}

export type AlgoName = "ICEBERG" | "ENHANCED_ICEBERG" | "TWAP";
export type AlgoPriceMode = "ACTIVE" | "PASSIVE";
export type AlgoStatus = "RUNNING" | "COMPLETED" | "CANCELLED" | "FAILED";

export interface AlgoTaskRequest {
  order: InsertOrderRequest;
  algo: AlgoName;
  price_mode: AlgoPriceMode;
  display_volume: number;
  levels: number;
  duration_sec: number;
  interval_sec: number;
  price_offset_ticks: number;
  max_children?: number;
}

export interface AlgoTaskSnapshot {
  task_id: string;
  account: string;
  algo: AlgoName;
  status: AlgoStatus;
  symbol: string;
  direction: "BUY" | "SELL";
  offset: string;
  target_volume: number;
  filled_volume: number;
  children_sent: number;
  active_volume: number;
  active_children: number;
  elapsed_ms: number;
  message: string;
}

export interface PortfolioTotals {
  balance: number;
  available: number;
  margin: number;
  float_profit?: number;
  close_profit?: number;
  commission?: number;
}

export interface PortfolioResponse {
  accounts: Record<string, unknown>;
  positions: Array<Record<string, unknown>>;
  totals: PortfolioTotals;
}

export interface KlineSubscription {
  symbol: string;
  duration_ns: number;
  view_width?: number;
}

export interface MarketStream {
  subscribe(symbols: string[], klines?: KlineSubscription[], topics?: string[]): void;
  setSubscription(symbols: string[], klines: KlineSubscription[], topics: string[]): void;
  close(): void;
}
