import { For, Show, createEffect, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import PayoffChart, { type PayoffLeg } from "../components/PayoffChart";
import OptionKlineSection from "./options/OptionKlineSection";
import OptionSurfacePanel from "./options/OptionSurfacePanel";
import {
  createMarketStream,
  getKline,
  getOptionAnalytics,
  getOptionChain,
  getOptionProducts,
  getOptionSurface,
  type InstrumentMeta,
  type KlineBar,
  type MarketStream,
  type OptionAnalytics,
  type OptionAnalyticsRow,
  type OptionChain,
  type OptionChainItem,
  type OptionGreeks,
  type OptionProduct,
  type OptionSurface,
  type Quote,
} from "../api/client";
import type { Bar } from "../data/mock";
import { mergeQuoteMap } from "../lib/quotes";
import { readOptionFocus, saveOptionFocus } from "../lib/storage";
import { virtualWindow } from "../lib/virtual";

interface Props {
  theme: "dark" | "light";
  density?: "standard" | "compact";
}

const KLINE_PERIODS = [
  { id: "1m", label: "1m", duration: 60_000_000_000 },
  { id: "5m", label: "5m", duration: 300_000_000_000 },
  { id: "15m", label: "15m", duration: 900_000_000_000 },
  { id: "30m", label: "30m", duration: 1_800_000_000_000 },
  { id: "1h", label: "1h", duration: 3_600_000_000_000 },
  { id: "1d", label: "1d", duration: 86_400_000_000_000 },
] as const;

import OptionChainPanel from "./options/OptionChainPanel";
import { WING_COLUMN_LABEL, type WingColumn } from "./options/optionChainLayout";

function toBars(bars: KlineBar[]): Bar[] {
  return bars
    .filter((bar) => Number.isFinite(bar.datetime) && bar.datetime > 0)
    .map((bar) => ({
      time: Math.floor(bar.datetime / 1_000_000_000),
      open: bar.open,
      high: bar.high,
      low: bar.low,
      close: bar.close,
      volume: bar.volume,
    }));
}

function priceOf(quote: Quote | undefined, instrument: InstrumentMeta | undefined): number {
  const value = quote?.last_price;
  if (typeof value === "number" && Number.isFinite(value) && value > 0) {
    return value;
  }
  return instrument?.last_price ?? 0;
}

export default function OptionsPage(props: Props) {
  const [products, setProducts] = createSignal<OptionProduct[]>([]);
  const [exchange, setExchange] = createSignal("");
  const [product, setProduct] = createSignal("");
  const [underlying, setUnderlying] = createSignal("");
  const [chain, setChain] = createSignal<OptionChain>();
  const [analytics, setAnalytics] = createSignal<OptionAnalytics>();
  const [analyticsError, setAnalyticsError] = createSignal("");
  const [surface, setSurface] = createSignal<OptionSurface>();
  const [surfaceError, setSurfaceError] = createSignal("");
  const [view, setView] = createSignal<"chain" | "surface">("chain");
  const [model, setModel] = createSignal<"european" | "american">("european");
  const [steps, setSteps] = createSignal(120);
  const [selected, setSelected] = createSignal<OptionChainItem[]>([]);
  const [focusedOption, setFocusedOption] = createSignal<OptionChainItem>();
  const [period, setPeriod] = createSignal<(typeof KLINE_PERIODS)[number]["id"]>("1m");
  const [quotes, setQuotes] = createSignal<Record<string, Quote>>({});
  const [optionBars, setOptionBars] = createSignal<Bar[]>([]);
  const [underlyingBars, setUnderlyingBars] = createSignal<Bar[]>([]);
  const [status, setStatus] = createSignal<"loading" | "live" | "mock" | "error">("loading");
  const [loadError, setLoadError] = createSignal("");
  const [optionScroll, setOptionScroll] = createSignal({ top: 0, height: 300 });
  const [wingRange, setWingRange] = createSignal(0);
  const [wingShift, setWingShift] = createSignal(0);
  const [hoverStrike, setHoverStrike] = createSignal<number>();
  let stream: MarketStream | undefined;
  let optionPanel: HTMLDivElement | undefined;
  let callWing: HTMLDivElement | undefined;
  let putWing: HTMLDivElement | undefined;
  let callHeadViewport: HTMLDivElement | undefined;
  let putHeadViewport: HTMLDivElement | undefined;
  let wingObserver: ResizeObserver | undefined;
  let syncingWings = false;
  let centeredChainKey = "";
  let chainGeneration = 0;
  let analyticsGeneration = 0;
  let surfaceGeneration = 0;
  let optionKlineGeneration = 0;
  let underlyingKlineGeneration = 0;

  const periodDuration = createMemo(
    () => KLINE_PERIODS.find((item) => item.id === period())?.duration ?? KLINE_PERIODS[0].duration,
  );

  const exchanges = createMemo(() => [...new Set(products().map((p) => p.exchange))].sort());
  const productsForExchange = createMemo(() =>
    products().filter((p) => !exchange() || p.exchange === exchange()),
  );
  const contracts = createMemo(() =>
    productsForExchange().filter((p) => !product() || p.product === product()),
  );
  const activeProduct = createMemo(
    () => productsForExchange().find((p) => p.product === product()),
  );

  const chainRows = createMemo(() => {
    const calls = new Map<number, OptionChainItem>();
    const puts = new Map<number, OptionChainItem>();
    for (const item of chain()?.calls ?? []) calls.set(item.strike_price, item);
    for (const item of chain()?.puts ?? []) puts.set(item.strike_price, item);
    return [...new Set([...calls.keys(), ...puts.keys()])]
      .sort((a, b) => a - b)
      .map((strike) => ({ strike, call: calls.get(strike), put: puts.get(strike) }));
  });

  const atmStrike = createMemo(() => {
    const fromAnalytics = analytics()?.atm_strike;
    if (typeof fromAnalytics === "number") return fromAnalytics;
    const spot = priceOf(chain()?.underlying_quote, chain()?.underlying_contract);
    if (!spot) return undefined;
    let best: number | undefined;
    for (const row of chainRows()) {
      if (best === undefined || Math.abs(row.strike - spot) < Math.abs(best - spot)) {
        best = row.strike;
      }
    }
    return best;
  });

  const firstSelected = () => selected()[0];
  const activeOption = () => focusedOption() ?? firstSelected();
  const quoteOf = (item?: OptionChainItem) => {
    if (!item) return undefined;
    return quotes()[item.instrument_id] ?? item.quote;
  };

  const optionRowHeight = createMemo(() => (props.density === "compact" ? 32 : 36));
  const optionWindow = createMemo(() =>
    virtualWindow(
      chainRows().length,
      optionScroll().top,
      optionScroll().height || 300,
      optionRowHeight(),
    ),
  );
  const visibleChainRows = createMemo(() => {
    const window = optionWindow();
    return chainRows().slice(window.start, window.end);
  });

  const analyticsBySymbol = createMemo(() => {
    const map = new Map<string, OptionAnalyticsRow>();
    for (const row of analytics()?.rows ?? []) map.set(row.instrument_id, row);
    return map;
  });

  const atmIv = createMemo(() => {
    const atm = analytics()?.atm_strike;
    if (atm === undefined) return undefined;
    const row = (analytics()?.rows ?? []).find(
      (item) => item.strike === atm && item.implied_volatility !== null,
    );
    return row?.implied_volatility ?? analytics()?.vol;
  });

  const payoffSpot = createMemo(
    () => priceOf(chain()?.underlying_quote, chain()?.underlying_contract) || 0,
  );
  const payoffLegs = createMemo<PayoffLeg[]>(() =>
    selected().map((item) => {
      const analyticsRow = analyticsBySymbol().get(item.instrument_id);
      return {
        id: item.instrument_id,
        instrumentId: item.instrument_id,
        optionClass: item.option_class === "PUT" ? "PUT" : "CALL",
        strike: item.strike_price,
        premium: priceOf(quoteOf(item), item),
        multiplier: item.volume_multiple || 1,
        iv: analyticsRow?.implied_volatility ?? atmIv() ?? 0.2,
      };
    }),
  );
  const payoffDefaultIv = createMemo(() => {
    const values = payoffLegs()
      .map((leg) => leg.iv)
      .filter((value) => Number.isFinite(value) && value > 0);
    if (values.length === 0) return atmIv() ?? 0.2;
    return values.reduce((sum, value) => sum + value, 0) / values.length;
  });
  const payoffDays = createMemo(() => {
    const expiry = chain()?.expire_datetime;
    if (!expiry) return 30;
    const days = (expiry * 1000 - Date.now()) / 86_400_000;
    return Number.isFinite(days) ? Math.max(0, days) : 30;
  });
  const payoffKey = createMemo(
    () =>
      `${chain()?.underlying ?? underlying()}|${chain()?.expire_datetime ?? 0}|${selected()
        .map((item) => item.instrument_id)
        .sort()
        .join(",")}`,
  );

  const surfaceRows = createMemo(() =>
    (surface()?.expiries ?? [])
      .flatMap((expiry) =>
        expiry.rows.map((row) => ({
          ...row,
          expire: expiry.expire_datetime,
          expiryTime: expiry.time_to_expiry,
          atmStrike: expiry.atm_strike,
        })),
      )
      // A real option chain can contain thousands of contracts. The surface
      // view is an ATM/term overview, so bound the DOM rows until it gets a
      // dedicated paginated/virtualized table.
      .slice(0, 400),
  );

  onMount(async () => {
    stream = createMarketStream({
      onQuote: (next) => setQuotes((previous) => mergeQuoteMap(previous, next)),
      onStatus: (next) => {
        if (next === "online") setStatus("live");
      },
    });
    try {
      const response = await getOptionProducts();
      const list = response.products;
      setProducts(list);
      const initial = list.find((p) => p.exchange === "SHFE") ?? list[0];
      if (!initial) {
        setStatus("mock");
        setLoadError("目录中没有可用期权");
        return;
      }
      setExchange(initial.exchange);
      setProduct(initial.product);
      setUnderlying(initial.underlying_symbol);
      setStatus("live");
    } catch (error) {
      setStatus("mock");
      setLoadError(error instanceof Error ? error.message : String(error));
    }
  });

  onCleanup(() => stream?.close());

  onMount(() => {
    const scheduleMeasure = () => window.requestAnimationFrame(() => measureWings());
    window.addEventListener("resize", scheduleMeasure);
    if (typeof ResizeObserver !== "undefined" && optionPanel) {
      wingObserver = new ResizeObserver(scheduleMeasure);
      if (callWing) wingObserver.observe(callWing);
      if (putWing) wingObserver.observe(putWing);
    }
    scheduleMeasure();
    void document.fonts?.ready.then(scheduleMeasure);
    onCleanup(() => {
      window.removeEventListener("resize", scheduleMeasure);
      wingObserver?.disconnect();
    });
  });

  createEffect(() => {
    // 行数变化会改变 scrollHeight，重新测量两翼的可展开宽度。
    chainRows().length;
    view();
    window.requestAnimationFrame(() => measureWings());
  });

  createEffect(() => {
    const target = underlying();
    if (!target) return;
    void loadChain(target);
  });

  createEffect(() => {
    const target = underlying();
    const response = chain();
    const currentModel = model();
    const currentSteps = steps();
    const currentView = view();
    if (!target || !response) return;
    void loadAnalytics(target, response, currentModel, currentSteps);
    // Surface can be significantly more expensive than the ATM chain; do not
    // request it until the user actually opens that tab.
    if (currentView === "surface") {
      void loadSurface(target, response, currentModel, currentSteps);
    }
  });

  createEffect(() => {
    const selectedOption = activeOption();
    const duration = periodDuration();
    if (!selectedOption) {
      setOptionBars([]);
      return;
    }
    void loadOptionKline(selectedOption.instrument_id, duration);
  });

  createEffect(() => {
    const target = chain()?.underlying;
    const duration = periodDuration();
    if (!target) {
      setUnderlyingBars([]);
      return;
    }
    void loadUnderlyingKline(target, duration);
  });

  createEffect(() => {
    if (!stream || !chain()) return;
    const duration = periodDuration();
    const focused = activeOption();
    const symbols = [
      chain()!.underlying,
      ...chain()!.calls.map((item) => item.instrument_id),
      ...chain()!.puts.map((item) => item.instrument_id),
    ];
    stream.subscribe(symbols, [
      { symbol: chain()!.underlying, duration_ns: duration },
      ...(focused ? [{ symbol: focused.instrument_id, duration_ns: duration }] : []),
    ]);
  });

  createEffect(() => {
    const rows = chainRows();
    const atm = atmStrike();
    const currentView = view();
    const height = optionRowHeight();
    if (currentView !== "chain" || rows.length === 0 || atm === undefined) return;
    const key = `${underlying()}|${rows.length}|${atm}|${height}`;
    if (key === centeredChainKey) return;
    window.requestAnimationFrame(() => {
      const panel = optionPanel;
      if (!panel || panel.clientHeight === 0) return;
      const index = rows.findIndex((row) => row.strike === atm);
      if (index < 0) return;
      const estimated = Math.max(0, index * height - panel.clientHeight / 2);
      panel.scrollTop = estimated;
      setOptionScroll({ top: estimated, height: panel.clientHeight });
      window.requestAnimationFrame(() => {
        const row = callWing?.querySelector(".option-atm-row") as HTMLElement | null;
        if (!row) {
          centeredChainKey = key;
          return;
        }
        const panelRect = panel.getBoundingClientRect();
        const rowRect = row.getBoundingClientRect();
        const top = Math.max(
          0,
          panel.scrollTop + rowRect.top - panelRect.top - panel.clientHeight / 2 +
            rowRect.height / 2,
        );
        panel.scrollTop = top;
        setOptionScroll({ top, height: panel.clientHeight });
        centeredChainKey = key;
      });
    });
  });

  async function loadChain(target: string) {
    const generation = ++chainGeneration;
    try {
      setStatus("loading");
      const response = await getOptionChain(target);
      if (generation !== chainGeneration) return;
      setChain(response);
      setSelected([]);
      centeredChainKey = "";
      const scope = response.underlying || target;
      const remembered = readOptionFocus(scope);
      const restored = remembered
        ? [...response.calls, ...response.puts].find(
            (item) => item.instrument_id === remembered,
          )
        : undefined;
      const spot = priceOf(response.underlying_quote, response.underlying_contract);
      let initialFocus = response.calls[0] ?? response.puts[0];
      if (spot > 0) {
        for (const item of response.calls) {
          if (!initialFocus || Math.abs(item.strike_price - spot) < Math.abs(initialFocus.strike_price - spot)) {
            initialFocus = item;
          }
        }
      }
      setFocusedOption(restored ?? initialFocus);
      const seed: Record<string, Quote> = { [target]: response.underlying_quote };
      for (const item of [...response.calls, ...response.puts]) {
        seed[item.instrument_id] = item.quote;
      }
      setQuotes((previous) => mergeQuoteMap(previous, seed));
      setLoadError("");
      setStatus("live");
    } catch (error) {
      if (generation !== chainGeneration) return;
      setStatus("error");
      setLoadError(error instanceof Error ? error.message : String(error));
    }
  }

  async function loadAnalytics(
    target: string,
    response: OptionChain,
    currentModel: "european" | "american",
    currentSteps: number,
  ) {
    const generation = ++analyticsGeneration;
    const spot = priceOf(response.underlying_quote, response.underlying_contract);
    setAnalyticsError("");
    try {
      const result = await getOptionAnalytics(target, {
        spot: spot > 0 ? spot : undefined,
        rate: 0.02,
        dividend: 0,
        vol: 0.2,
        window: 20,
        model: currentModel,
        steps: currentSteps,
      });
      if (generation !== analyticsGeneration) return;
      setAnalytics(result);
      setAnalyticsError("");
    } catch (error) {
      if (generation !== analyticsGeneration) return;
      setAnalytics(undefined);
      setAnalyticsError(error instanceof Error ? error.message : String(error));
    }
  }

  async function loadSurface(
    target: string,
    response: OptionChain,
    currentModel: "european" | "american",
    currentSteps: number,
  ) {
    const generation = ++surfaceGeneration;
    const spot = priceOf(response.underlying_quote, response.underlying_contract);
    setSurfaceError("");
    try {
      const result = await getOptionSurface(target, {
        spot: spot > 0 ? spot : undefined,
        rate: 0.02,
        dividend: 0,
        vol: 0.2,
        model: currentModel,
        steps: currentSteps,
      });
      if (generation !== surfaceGeneration) return;
      setSurface(result);
      setSurfaceError("");
    } catch (error) {
      if (generation !== surfaceGeneration) return;
      setSurface(undefined);
      setSurfaceError(error instanceof Error ? error.message : String(error));
    }
  }

  async function loadOptionKline(optionSymbol: string, durationNs: number) {
    const generation = ++optionKlineGeneration;
    try {
      const response = await getKline(optionSymbol, durationNs);
      if (generation !== optionKlineGeneration) return;
      setOptionBars(toBars(response.bars));
    } catch {
      if (generation === optionKlineGeneration) setOptionBars([]);
    }
  }

  async function loadUnderlyingKline(underlyingSymbol: string, durationNs: number) {
    const generation = ++underlyingKlineGeneration;
    try {
      const response = await getKline(underlyingSymbol, durationNs);
      if (generation !== underlyingKlineGeneration) return;
      setUnderlyingBars(toBars(response.bars));
    } catch {
      if (generation === underlyingKlineGeneration) setUnderlyingBars([]);
    }
  }

  function selectExchange(next: string) {
    setExchange(next);
    const firstProduct = products().find((p) => p.exchange === next);
    if (firstProduct) {
      setProduct(firstProduct.product);
      setUnderlying(firstProduct.underlying_symbol);
    }
  }

  function selectProduct(next: string) {
    setProduct(next);
    const firstContract = products().find(
      (p) => p.exchange === exchange() && p.product === next,
    );
    if (firstContract) setUnderlying(firstContract.underlying_symbol);
  }

  function toggleOption(item: OptionChainItem) {
    setSelected((previous) => {
      if (previous.some((entry) => entry.instrument_id === item.instrument_id)) {
        return previous.filter((entry) => entry.instrument_id !== item.instrument_id);
      }
      return previous.length >= 4 ? previous : [...previous, item];
    });
  }

  function focusOption(item?: OptionChainItem) {
    if (!item) return;
    setFocusedOption(item);
    saveOptionFocus(chain()?.underlying ?? underlying(), item.instrument_id);
  }

  function isFocused(item?: OptionChainItem) {
    return !!item && focusedOption()?.instrument_id === item.instrument_id;
  }

  function isSelected(item?: OptionChainItem) {
    return !!item && selected().some((entry) => entry.instrument_id === item.instrument_id);
  }

  function greekValue(item: OptionChainItem | undefined, key: keyof OptionGreeks): string {
    const value = analyticsBySymbol().get(item?.instrument_id ?? "")?.greeks[key];
    if (typeof value !== "number" || !Number.isFinite(value)) return "—";
    return value.toFixed(key === "gamma" ? 3 : 2);
  }

  function selectionCell(item: OptionChainItem | undefined, side: "call" | "put") {
    return (
      <td data-side={side} class="option-select-cell">
        <input
          type="checkbox"
          aria-label={`选择 ${item?.instrument_id ?? "期权"}`}
          checked={isSelected(item)}
          disabled={!item}
          onChange={() => item && toggleOption(item)}
        />
      </td>
    );
  }

  function lastPriceText(item?: OptionChainItem) {
    if (!item) return "—";
    const value = priceOf(quoteOf(item), item);
    return Number.isFinite(value) && value > 0 ? value.toFixed(2) : "—";
  }

  function wingColumnCell(item: OptionChainItem | undefined, side: "call" | "put", column: WingColumn) {
    if (column === "select") return selectionCell(item, side);
    const heat = heatStyle(item);
    if (column === "last") {
      return (
        <td
          data-side={side}
          class={`mono option-last-cell ${side === "call" ? "positive" : "negative"}`}
          style={heat}
        >
          {lastPriceText(item)}
        </td>
      );
    }
    if (column === "change") {
      return (
        <td
          data-side={side}
          class={quoteChange(item) >= 0 ? "positive" : "negative"}
          style={heat}
        >
          {formatChange(item)}
        </td>
      );
    }
    if (column === "iv") {
      return (
        <td data-side={side} class="mono" style={heat}>
          {ivOf(item)}
        </td>
      );
    }
    if (column === "volume") {
      return (
        <td data-side={side} class="mono" style={heat}>
          {volumeOf(item)}
        </td>
      );
    }
    if (column === "oi") {
      return (
        <td data-side={side} class="mono" style={heat}>
          {openInterestOf(item)}
        </td>
      );
    }
    return (
      <td
        data-side={side}
        data-greek={column}
        class="mono greek-cell"
        title={WING_COLUMN_LABEL[column]}
        style={heat}
      >
        {greekValue(item, column as keyof OptionGreeks)}
      </td>
    );
  }

  function optionRowClass(row: { strike: number; call?: OptionChainItem; put?: OptionChainItem }) {
    return [
      row.strike === atmStrike() ? "option-atm-row" : "",
      isFocused(row.call) || isFocused(row.put) ? "option-focused-row" : "",
      hoverStrike() === row.strike ? "option-hover-row" : "",
    ]
      .filter(Boolean)
      .join(" ");
  }

  function measureWings() {
    const call = callWing;
    const put = putWing;
    if (!call || !put) return;
    const max = Math.max(
      0,
      call.scrollWidth - call.clientWidth,
      put.scrollWidth - put.clientWidth,
    );
    setWingRange(max);
    const shift = Math.min(wingShift(), max);
    setWingShift(shift);
    syncingWings = true;
    call.scrollLeft = max - shift;
    put.scrollLeft = shift;
    if (callHeadViewport) callHeadViewport.scrollLeft = max - shift;
    if (putHeadViewport) putHeadViewport.scrollLeft = shift;
    window.requestAnimationFrame(() => {
      syncingWings = false;
    });
  }

  function applyWingShift(value: number) {
    const max = wingRange();
    const shift = Math.max(0, Math.min(max, Math.round(value)));
    if (callWing) callWing.scrollLeft = max - shift;
    if (putWing) putWing.scrollLeft = shift;
    if (callHeadViewport) callHeadViewport.scrollLeft = max - shift;
    if (putHeadViewport) putHeadViewport.scrollLeft = shift;
    setWingShift(shift);
    syncingWings = true;
    window.requestAnimationFrame(() => {
      syncingWings = false;
    });
  }

  function onWingScroll(side: "call" | "put", event: Event & { currentTarget: HTMLDivElement }) {
    if (syncingWings) return;
    const shift =
      side === "call"
        ? wingRange() - event.currentTarget.scrollLeft
        : event.currentTarget.scrollLeft;
    applyWingShift(shift);
  }

  function onWingWheel(event: WheelEvent) {
    const horizontal = Math.abs(event.deltaX) > Math.abs(event.deltaY) || event.shiftKey;
    if (horizontal) {
      event.preventDefault();
      const delta = event.deltaX !== 0 ? event.deltaX : event.deltaY;
      applyWingShift(wingShift() + delta);
      return;
    }
    if (optionPanel) {
      event.preventDefault();
      optionPanel.scrollTop += event.deltaY;
      setOptionScroll({
        top: optionPanel.scrollTop,
        height: optionPanel.clientHeight || 300,
      });
    }
  }

  return (
    <section class="page-view">
      <div class="page-heading compact-heading">
        <div>
          <span class="eyebrow">OPTIONS DESK</span>
          <h1>期权链 <span class={`source-badge ${status() === "live" ? "live" : ""}`}>{status().toUpperCase()}</span></h1>
        </div>
        <div class="option-selectors">
          <label>
            <span>交易所</span>
            <select value={exchange()} onChange={(event) => selectExchange(event.currentTarget.value)}>
              <For each={exchanges()}>{(item) => <option value={item}>{item}</option>}</For>
            </select>
          </label>
          <label>
            <span>品种</span>
            <select value={product()} onChange={(event) => selectProduct(event.currentTarget.value)}>
              <For each={[...new Set(productsForExchange().map((p) => p.product))]}>
                {(item) => <option value={item}>{item}</option>}
              </For>
            </select>
          </label>
          <label>
            <span>合约</span>
            <select value={underlying()} onChange={(event) => setUnderlying(event.currentTarget.value)}>
              <For each={contracts()}>
                {(item) => <option value={item.underlying_symbol}>{item.underlying_symbol}</option>}
              </For>
            </select>
          </label>
          <div class="expiry-chip">
            <span>到期</span>
            <strong>{activeProduct()?.expire_datetime ? new Date(activeProduct()!.expire_datetime * 1000).toLocaleDateString("zh-CN") : "—"}</strong>
          </div>
        </div>
      </div>

      <div class="option-toolbar">
        <div class="exchange-tabs">
          <button
            type="button"
            class={view() === "chain" ? "active" : ""}
            onClick={() => setView("chain")}
          >
            T型报价
          </button>
          <button
            type="button"
            class={view() === "surface" ? "active" : ""}
            onClick={() => setView("surface")}
          >
            波动率曲面
          </button>
        </div>
        <div class="option-model">
          <label>
            <span>模型</span>
            <select
              value={model()}
              onChange={(event) =>
                setModel(event.currentTarget.value === "american" ? "american" : "european")
              }
            >
              <option value="european">欧式 BS</option>
              <option value="american">美式 CRR</option>
            </select>
          </label>
          <label>
            <span>步数</span>
            <input
              type="number"
              min="10"
              max="1000"
              step="10"
              value={steps()}
              onInput={(event) =>
                setSteps(Math.max(10, Math.min(1000, Number(event.currentTarget.value) || 120)))
              }
            />
          </label>
        </div>
        <div class="option-summary">
          <span>认沽/认购 <strong>{chain() ? ((chain()!.calls.length / Math.max(1, chain()!.puts.length)) * 100).toFixed(0) : "—"}%</strong></span>
          <span>平值行权价 <strong>{atmStrike() ?? "—"}</strong></span>
          <span>平值隐波 <strong>{atmIv() !== undefined ? `${(atmIv()! * 100).toFixed(1)}%` : "—"}</strong></span>
          <span>总持仓 <strong>{chain() ? (chain()!.calls.length + chain()!.puts.length).toLocaleString("zh-CN") : "—"}</strong></span>
        </div>
        <span class={`source-badge ${status() === "live" ? "live" : ""}`}>
          {loadError() || analyticsError() || (status() === "live" ? "实时行情" : "等待后端")}
        </span>
      </div>

      <Show when={view() === "chain"}>
        <OptionChainPanel
          rows={chainRows()}
          visibleRows={visibleChainRows()}
          windowing={optionWindow()}
          selectedCount={selected().length}
          wingRange={wingRange()}
          wingShift={wingShift()}
          payoffSpot={payoffSpot()}
          payoffLegs={payoffLegs()}
          payoffDefaultIv={payoffDefaultIv()}
          payoffDays={payoffDays()}
          payoffKey={payoffKey()}
          onHoverStrike={setHoverStrike}
          onFocusOption={focusOption}
          onRemovePayoff={(id) => {
            const item = selected().find((entry) => entry.instrument_id === id);
            if (item) toggleOption(item);
          }}
          onWingShift={applyWingShift}
          onWingScroll={onWingScroll}
          onWingWheel={onWingWheel}
          onOptionScroll={(event) => {
            const target = event.currentTarget;
            setOptionScroll({
              top: target.scrollTop,
              height: target.clientHeight || 300,
            });
          }}
          setOptionPanel={(element) => {
            optionPanel = element;
          }}
          setCallWing={(element) => {
            callWing = element;
          }}
          setPutWing={(element) => {
            putWing = element;
          }}
          setCallHeadViewport={(element) => {
            callHeadViewport = element;
          }}
          setPutHeadViewport={(element) => {
            putHeadViewport = element;
          }}
          wingColumnCell={wingColumnCell}
          optionRowClass={optionRowClass}
        />
      </Show>

      <Show when={view() === "surface"}>
        <OptionSurfacePanel
          rows={surfaceRows()}
          model={model()}
          steps={steps()}
          error={surfaceError()}
        />
      </Show>

      <OptionKlineSection
        periods={KLINE_PERIODS}
        period={period()}
        activeOptionId={activeOption()?.instrument_id}
        optionBars={optionBars()}
        underlying={chain()?.underlying ?? ""}
        underlyingBars={underlyingBars()}
        theme={props.theme}
        onPeriod={(next) => setPeriod(next as (typeof KLINE_PERIODS)[number]["id"])}
      />
    </section>
  );

  function volumeOf(item?: OptionChainItem) {
    const value = quoteOf(item)?.volume;
    return typeof value === "number" && Number.isFinite(value) ? value.toLocaleString("zh-CN") : "—";
  }

  function openInterestOf(item?: OptionChainItem) {
    const value = quoteOf(item)?.open_interest;
    return typeof value === "number" && Number.isFinite(value)
      ? value.toLocaleString("zh-CN")
      : "—";
  }

  function ivOf(item?: OptionChainItem) {
    const value = analyticsBySymbol().get(item?.instrument_id ?? "")?.implied_volatility;
    return typeof value === "number" && Number.isFinite(value) ? `${(value * 100).toFixed(1)}%` : "—";
  }

  function heatStyle(item?: OptionChainItem) {
    const quote = quoteOf(item);
    if (!quote || typeof quote.last_price !== "number") return {};
    const previous = quote.pre_settlement ?? quote.pre_close;
    if (typeof previous !== "number" || previous <= 0) return {};
    const pct = ((quote.last_price - previous) / previous) * 100;
    const alpha = Math.min(0.28, Math.max(0.03, Math.abs(pct) / 100));
    return {
      background:
        pct >= 0
          ? `rgba(22, 199, 132, ${alpha.toFixed(3)})`
          : `rgba(234, 57, 67, ${alpha.toFixed(3)})`,
    };
  }

  function quoteChange(item?: OptionChainItem) {
    const quote = quoteOf(item);
    if (!quote || typeof quote.last_price !== "number") return 0;
    const previous = quote.pre_settlement ?? quote.pre_close;
    if (typeof previous !== "number" || previous <= 0) return 0;
    return quote.last_price - previous;
  }

  function formatChange(item?: OptionChainItem) {
    const change = quoteChange(item);
    return `${change >= 0 ? "+" : ""}${change.toFixed(2)}`;
  }
}
