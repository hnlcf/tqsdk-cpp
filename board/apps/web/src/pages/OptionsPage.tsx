import { Show, createEffect, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import {
  createMarketStream,
  getKline,
  getOptionAnalytics,
  getOptionChain,
  getOptionProducts,
  getOptionSurface,
  type MarketStream,
  type OptionAnalytics,
  type OptionChain,
  type OptionChainItem,
  type OptionProduct,
  type OptionSurface,
  type Quote,
  type KlineBar,
} from "../api/client";
import type { Bar } from "../data/mock";
import { mergeQuoteMap } from "../lib/quotes";
import { readOptionFocus, saveOptionFocus } from "../lib/storage";
import { virtualWindow } from "../lib/virtual";
import OptionChainPanel from "./options/OptionChainPanel";
import OptionKlineSection from "./options/OptionKlineSection";
import OptionSurfacePanel from "./options/OptionSurfacePanel";
import { OptionSelectors, OptionToolbar } from "./options/OptionToolbar";
import { createOptionCells } from "./options/optionCells";
import {
  atmImpliedVolatility,
  averageLegIv,
  buildChainRows,
  buildPayoffLegs,
  buildSurfaceRows,
  daysToExpiry,
  findAtmStrike,
  indexAnalytics,
  initialOptionFocus,
  mergeOptionBars,
  payoffKey,
  priceOf,
  quoteSeedForChain,
  spotPriceOf,
  toBars,
} from "./options/optionData";
import { useOptionWings } from "./options/useOptionWings";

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
  const [hoverStrike, setHoverStrike] = createSignal<number>();
  let stream: MarketStream | undefined;
  let chainGeneration = 0;
  let analyticsGeneration = 0;
  let surfaceGeneration = 0;
  let optionKlineGeneration = 0;
  let underlyingKlineGeneration = 0;

  const periodDuration = createMemo(
    () =>
      KLINE_PERIODS.find((item) => item.id === period())?.duration ?? KLINE_PERIODS[0].duration,
  );

  const exchanges = createMemo(() => [...new Set(products().map((item) => item.exchange))].sort());
  const productsForExchange = createMemo(() =>
    products().filter((item) => !exchange() || item.exchange === exchange()),
  );
  const contracts = createMemo(() =>
    productsForExchange().filter((item) => !product() || item.product === product()),
  );
  const activeProduct = createMemo(() =>
    productsForExchange().find((item) => item.product === product()),
  );

  const chainRows = createMemo(() => buildChainRows(chain()));
  const atmStrike = createMemo(() => findAtmStrike(chain(), analytics()));
  const firstSelected = () => selected()[0];
  const activeOption = () => focusedOption() ?? firstSelected();
  const quoteOf = (item?: OptionChainItem) => {
    if (!item) return undefined;
    return quotes()[item.instrument_id] ?? item.quote;
  };

  const optionRowHeight = createMemo(() => (props.density === "compact" ? 32 : 36));
  const wings = useOptionWings({
    chainRows,
    atmStrike,
    underlying,
    view,
    rowHeight: optionRowHeight,
  });
  const optionWindow = createMemo(() =>
    virtualWindow(
      chainRows().length,
      wings.optionScroll().top,
      wings.optionScroll().height || 300,
      optionRowHeight(),
    ),
  );
  const visibleChainRows = createMemo(() => {
    const window = optionWindow();
    return chainRows().slice(window.start, window.end);
  });
  // Option chains can contain hundreds of contracts. Keep the live quote
  // subscription bounded to what is on screen (plus focused/selected legs)
  // and let the stream release rows that scroll out of view.
  const visibleOptionSymbols = createMemo(() => {
    const symbols = new Set<string>();
    for (const row of visibleChainRows()) {
      if (row.call) symbols.add(row.call.instrument_id);
      if (row.put) symbols.add(row.put.instrument_id);
    }
    return [...symbols];
  });

  const analyticsBySymbol = createMemo(() => indexAnalytics(analytics()));
  const atmIv = createMemo(() => atmImpliedVolatility(analytics()));

  const payoffSpot = createMemo(
    () => spotPriceOf(chain()?.underlying_quote, chain()?.underlying_contract) || 0,
  );
  const payoffLegs = createMemo(() =>
    buildPayoffLegs({
      selected: selected(),
      analyticsBySymbol: analyticsBySymbol(),
      quoteOf,
      fallbackIv: atmIv(),
    }),
  );
  const payoffDefaultIv = createMemo(() => averageLegIv(payoffLegs(), atmIv()));
  const payoffDays = createMemo(() => daysToExpiry(chain()));
  const payoffSelectionKey = createMemo(() => payoffKey(chain(), underlying(), selected()));

  const surfaceRows = createMemo(() => buildSurfaceRows(surface()));

  const cells = createOptionCells({
    selected,
    focusedOption,
    analyticsBySymbol,
    atmStrike,
    hoverStrike,
    quoteOf,
    onToggle: toggleOption,
  });

  onMount(async () => {
    stream = createMarketStream({
      onQuote: (next) => setQuotes((previous) => mergeQuoteMap(previous, next)),
      onKline: (symbol, duration, payload) => {
        if (Number(duration) !== periodDuration()) return;
        const update = payload as { reset?: boolean; bars?: KlineBar[] };
        const incoming = toBars(update.bars ?? []);
        if (incoming.length === 0) return;
        if (symbol === activeOption()?.instrument_id) {
          setOptionBars((previous) => mergeOptionBars(previous, incoming, update.reset));
        }
        if (symbol === chain()?.underlying) {
          setUnderlyingBars((previous) => mergeOptionBars(previous, incoming, update.reset));
        }
      },
      onStatus: (next) => {
        if (next === "online") setStatus("live");
      },
    });
    try {
      const response = await getOptionProducts();
      const list = response.products;
      setProducts(list);
      const initial = list.find((item) => item.exchange === "SHFE") ?? list[0];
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
    const currentChain = chain();
    if (!stream || !currentChain) return;
    const duration = periodDuration();
    const focused = activeOption();
    const symbols = [
      ...new Set([
        currentChain.underlying,
        ...visibleOptionSymbols(),
        ...selected().map((item) => item.instrument_id),
        ...(focused ? [focused.instrument_id] : []),
      ]),
    ].filter(Boolean);
    if (symbols.length === 0) return;
    stream.setSubscription(
      symbols,
      [
        { symbol: currentChain.underlying, duration_ns: duration },
        ...(focused ? [{ symbol: focused.instrument_id, duration_ns: duration }] : []),
      ],
      ["account", "orders", "positions", "trades"],
    );
  });

  async function loadChain(target: string) {
    const generation = ++chainGeneration;
    try {
      setStatus("loading");
      const response = await getOptionChain(target);
      if (generation !== chainGeneration) return;
      setChain(response);
      setSelected([]);
      const scope = response.underlying || target;
      const remembered = readOptionFocus(scope);
      setFocusedOption(initialOptionFocus(response, remembered));
      setQuotes((previous) => mergeQuoteMap(previous, quoteSeedForChain(target, response)));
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
    const spot = spotPriceOf(response.underlying_quote, response.underlying_contract);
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
    const spot = spotPriceOf(response.underlying_quote, response.underlying_contract);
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
    const firstProduct = products().find((item) => item.exchange === next);
    if (firstProduct) {
      setProduct(firstProduct.product);
      setUnderlying(firstProduct.underlying_symbol);
    }
  }

  function selectProduct(next: string) {
    setProduct(next);
    const firstContract = products().find(
      (item) => item.exchange === exchange() && item.product === next,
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

  return (
    <section class="page-view">
      <div class="page-heading compact-heading">
        <div>
          <span class="eyebrow">OPTIONS DESK</span>
          <h1>
            期权链{" "}
            <span class={`source-badge ${status() === "live" ? "live" : ""}`}>
              {status().toUpperCase()}
            </span>
          </h1>
        </div>
        <OptionSelectors
          productsForExchange={productsForExchange()}
          exchanges={exchanges()}
          contracts={contracts()}
          exchange={exchange()}
          product={product()}
          underlying={underlying()}
          activeProduct={activeProduct()}
          onExchange={selectExchange}
          onProduct={selectProduct}
          onUnderlying={setUnderlying}
        />
      </div>

      <OptionToolbar
        view={view()}
        model={model()}
        steps={steps()}
        chain={chain()}
        atmStrike={atmStrike()}
        atmIv={atmIv()}
        status={status()}
        loadError={loadError()}
        analyticsError={analyticsError()}
        onView={setView}
        onModel={setModel}
        onSteps={setSteps}
      />

      <Show when={view() === "chain"}>
        <OptionChainPanel
          rows={chainRows()}
          visibleRows={visibleChainRows()}
          windowing={optionWindow()}
          selectedCount={selected().length}
          wingRange={wings.wingRange()}
          wingShift={wings.wingShift()}
          payoffSpot={payoffSpot()}
          payoffLegs={payoffLegs()}
          payoffDefaultIv={payoffDefaultIv()}
          payoffDays={payoffDays()}
          payoffKey={payoffSelectionKey()}
          onHoverStrike={setHoverStrike}
          onFocusOption={focusOption}
          onRemovePayoff={(id) => {
            const item = selected().find((entry) => entry.instrument_id === id);
            if (item) toggleOption(item);
          }}
          onWingShift={wings.applyWingShift}
          onWingScroll={wings.onWingScroll}
          onWingWheel={wings.onWingWheel}
          onOptionScroll={wings.onOptionScroll}
          setOptionPanel={wings.setOptionPanel}
          setCallWing={wings.setCallWing}
          setPutWing={wings.setPutWing}
          setCallHeadViewport={wings.setCallHeadViewport}
          setPutHeadViewport={wings.setPutHeadViewport}
          wingColumnCell={cells.wingColumnCell}
          optionRowClass={cells.optionRowClass}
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
}
