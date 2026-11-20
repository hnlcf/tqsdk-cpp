import { For, Show, createEffect, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import KLineChart from "../chart/KLineChart";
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
  type OptionProduct,
  type OptionSurface,
  type Quote,
} from "../api/client";
import type { Bar } from "../data/mock";
import { virtualWindow } from "../lib/virtual";

interface Props {
  theme: "dark" | "light";
  density?: "standard" | "compact";
}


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
  const [view, setView] = createSignal<"chain" | "surface" | "greeks">("chain");
  const [model, setModel] = createSignal<"european" | "american">("european");
  const [steps, setSteps] = createSignal(120);
  const [selected, setSelected] = createSignal<OptionChainItem[]>([]);
  const [quotes, setQuotes] = createSignal<Record<string, Quote>>({});
  const [optionBars, setOptionBars] = createSignal<Bar[]>([]);
  const [underlyingBars, setUnderlyingBars] = createSignal<Bar[]>([]);
  const [status, setStatus] = createSignal<"loading" | "live" | "mock" | "error">("loading");
  const [loadError, setLoadError] = createSignal("");
  const [optionScroll, setOptionScroll] = createSignal({ top: 0, height: 300 });
  let stream: MarketStream | undefined;
  let chainGeneration = 0;
  let analyticsGeneration = 0;
  let surfaceGeneration = 0;
  let optionKlineGeneration = 0;
  let underlyingKlineGeneration = 0;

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

  const firstSelected = () => selected()[0];
  const quoteOf = (item?: OptionChainItem) => {
    if (!item) return undefined;
    return quotes()[item.instrument_id] ?? item.quote;
  };

  const optionRowHeight = createMemo(() => (props.density === "compact" ? 20 : 24));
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
      onQuote: (next) => setQuotes((previous) => ({ ...previous, ...next })),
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
    const selectedOption = firstSelected();
    if (!selectedOption) {
      setOptionBars([]);
      return;
    }
    void loadOptionKline(selectedOption.instrument_id);
  });

  createEffect(() => {
    const target = chain()?.underlying;
    if (!target) {
      setUnderlyingBars([]);
      return;
    }
    void loadUnderlyingKline(target);
  });

  createEffect(() => {
    if (!stream || !chain()) return;
    const symbols = [
      chain()!.underlying,
      ...chain()!.calls.map((item) => item.instrument_id),
      ...chain()!.puts.map((item) => item.instrument_id),
    ];
    stream.subscribe(symbols, [
      { symbol: chain()!.underlying, duration_ns: 60_000_000_000 },
      ...(firstSelected()
        ? [{ symbol: firstSelected()!.instrument_id, duration_ns: 60_000_000_000 }]
        : []),
    ]);
  });

  async function loadChain(target: string) {
    const generation = ++chainGeneration;
    try {
      setStatus("loading");
      const response = await getOptionChain(target);
      if (generation !== chainGeneration) return;
      setChain(response);
      setSelected([]);
      const seed: Record<string, Quote> = { [target]: response.underlying_quote };
      for (const item of [...response.calls, ...response.puts]) {
        seed[item.instrument_id] = item.quote;
      }
      setQuotes((previous) => ({ ...previous, ...seed }));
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
        window: 6,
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

  async function loadOptionKline(optionSymbol: string) {
    const generation = ++optionKlineGeneration;
    try {
      const response = await getKline(optionSymbol, 60_000_000_000);
      if (generation !== optionKlineGeneration) return;
      setOptionBars(toBars(response.bars));
    } catch {
      if (generation === optionKlineGeneration) setOptionBars([]);
    }
  }

  async function loadUnderlyingKline(underlyingSymbol: string) {
    const generation = ++underlyingKlineGeneration;
    try {
      const response = await getKline(underlyingSymbol, 60_000_000_000);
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

  function isSelected(item?: OptionChainItem) {
    return !!item && selected().some((entry) => entry.instrument_id === item.instrument_id);
  }

  const payoffPath = createMemo(() => {
    const items = selected();
    const base =
      priceOf(chain()?.underlying_quote, chain()?.underlying_contract) ||
      priceOf(quoteOf(firstSelected()), firstSelected());
    if (items.length === 0 || !base) return "";
    const strikes = items.map((item) => item.strike_price).filter((value) => value > 0);
    const low = Math.min(base, ...strikes) * 0.82;
    const high = Math.max(base, ...strikes) * 1.18;
    if (high <= low) return "";
    const points: Array<[number, number]> = [];
    for (let i = 0; i <= 100; i++) {
      const spot = low + ((high - low) * i) / 100;
      let profit = 0;
      for (const item of items) {
        const premium = priceOf(quoteOf(item), item);
        const intrinsic =
          item.option_class === "CALL"
            ? Math.max(spot - item.strike_price, 0)
            : Math.max(item.strike_price - spot, 0);
        profit += (intrinsic - premium) * (item.volume_multiple || 1);
      }
      points.push([spot, profit]);
    }
    const yValues = points.map(([, y]) => y);
    const yMin = Math.min(0, ...yValues);
    const yMax = Math.max(0, ...yValues);
    const ySpan = yMax - yMin || 1;
    const path = points
      .map(([x, y], index) => {
        const px = ((x - low) / (high - low)) * 620 + 10;
        const py = 160 - ((y - yMin) / ySpan) * 135;
        return `${index === 0 ? "M" : "L"} ${px.toFixed(2)} ${py.toFixed(2)}`;
      })
      .join(" ");
    return path;
  });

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
          <button
            type="button"
            class={view() === "greeks" ? "active" : ""}
            onClick={() => setView("greeks")}
          >
            希腊字母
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
          <span>平值行权价 <strong>{analytics()?.atm_strike ?? "—"}</strong></span>
          <span>平值隐波 <strong>{atmIv() !== undefined ? `${(atmIv()! * 100).toFixed(1)}%` : "—"}</strong></span>
          <span>总持仓 <strong>{chain() ? (chain()!.calls.length + chain()!.puts.length).toLocaleString("zh-CN") : "—"}</strong></span>
        </div>
        <span class={`source-badge ${status() === "live" ? "live" : ""}`}>{loadError() || (status() === "live" ? "实时行情" : "等待后端")}</span>
      </div>

      <Show when={view() !== "surface"}>
        <div
          class="panel data-panel option-panel"
          onScroll={(event) => {
            const target = event.currentTarget;
            setOptionScroll({ top: target.scrollTop, height: target.clientHeight || 300 });
          }}
        >
          <table class="option-table">
            <thead>
              <tr class="option-group-head">
                <th colSpan={6} class="positive">认购 CALLS</th>
                <th class="strike-head">行权价</th>
                <th colSpan={6} class="negative">认沽 PUTS</th>
              </tr>
              <tr>
                <th>选</th>
                <th>最新</th>
                <th>涨跌</th>
                <th>成交量</th>
                <th>持仓</th>
                <th>IV</th>
                <th class="strike-head">行权价</th>
                <th>IV</th>
                <th>持仓</th>
                <th>成交量</th>
                <th>涨跌</th>
                <th>最新</th>
                <th>选</th>
              </tr>
            </thead>
            <tbody>
              <Show when={optionWindow().paddingTop > 0}>
                <tr class="option-spacer" style={{ height: `${optionWindow().paddingTop}px` }}>
                  <td colSpan={13} />
                </tr>
              </Show>
              <For each={visibleChainRows()}>
                {(row) => (
                  <tr class={row.strike === analytics()?.atm_strike ? "option-atm-row" : ""}>
                    <td><input type="checkbox" checked={isSelected(row.call)} onChange={() => row.call && toggleOption(row.call)} /></td>
                    <td class="mono positive" style={heatStyle(row.call)}>{priceOf(quoteOf(row.call), row.call).toFixed(2)}</td>
                    <td class={quoteChange(row.call) >= 0 ? "positive" : "negative"} style={heatStyle(row.call)}>{formatChange(row.call)}</td>
                    <td class="mono" style={heatStyle(row.call)}>{volumeOf(row.call)}</td>
                    <td class="mono" style={heatStyle(row.call)}>{openInterestOf(row.call)}</td>
                    <td class="mono positive" style={heatStyle(row.call)}>{ivOf(row.call)}</td>
                    <td class="strike-cell mono">{row.strike}</td>
                    <td class="mono negative" style={heatStyle(row.put)}>{ivOf(row.put)}</td>
                    <td class="mono" style={heatStyle(row.put)}>{openInterestOf(row.put)}</td>
                    <td class="mono" style={heatStyle(row.put)}>{volumeOf(row.put)}</td>
                    <td class={quoteChange(row.put) >= 0 ? "positive" : "negative"} style={heatStyle(row.put)}>{formatChange(row.put)}</td>
                    <td class="mono negative" style={heatStyle(row.put)}>{priceOf(quoteOf(row.put), row.put).toFixed(2)}</td>
                    <td><input type="checkbox" checked={isSelected(row.put)} onChange={() => row.put && toggleOption(row.put)} /></td>
                  </tr>
                )}
              </For>
              <Show when={optionWindow().paddingBottom > 0}>
                <tr class="option-spacer" style={{ height: `${optionWindow().paddingBottom}px` }}>
                  <td colSpan={13} />
                </tr>
              </Show>
            </tbody>
          </table>
          {chainRows().length === 0 && <div class="empty-state">{loadError() || "没有可用期权链"}</div>}
        </div>
      </Show>

      <Show when={view() === "surface"}>
        <div class="panel data-panel option-surface-panel">
          <div class="panel-heading">
            <div>
              <span class="eyebrow">VOL SURFACE</span>
              <h2>隐含波动率曲面</h2>
            </div>
            <span class="muted">
              {model() === "american" ? "美式 CRR" : "欧式 BS"} · {steps()} 步
            </span>
          </div>
          <div class="table-scroll">
            <table class="option-surface-table">
              <thead>
                <tr>
                  <th>到期</th>
                  <th>距到期</th>
                  <th>行权价</th>
                  <th>类型</th>
                  <th>市场价</th>
                  <th>IV</th>
                  <th>理论价</th>
                  <th>Delta</th>
                  <th>Gamma</th>
                </tr>
              </thead>
              <tbody>
                <For each={surfaceRows()}>
                  {(row) => (
                    <tr>
                      <td class="mono">{new Date(row.expire * 1000).toLocaleDateString("zh-CN")}</td>
                      <td class="mono">{row.expiryTime.toFixed(3)}y</td>
                      <td class="mono strong">{row.strike}</td>
                      <td class={row.right === "CALL" ? "positive" : "negative"}>{row.right}</td>
                      <td class="mono">{row.market_price === null ? "—" : row.market_price.toFixed(2)}</td>
                      <td class="mono">
                        {row.implied_volatility === null ? "—" : `${(row.implied_volatility * 100).toFixed(2)}%`}
                      </td>
                      <td class="mono">{row.price.toFixed(4)}</td>
                      <td class="mono">{row.greeks.delta.toFixed(4)}</td>
                      <td class="mono">{row.greeks.gamma.toFixed(4)}</td>
                    </tr>
                  )}
                </For>
              </tbody>
            </table>
            <Show when={surfaceRows().length === 0}>
              <div class="empty-state">{surfaceError() || "正在计算波动率曲面"}</div>
            </Show>
          </div>
        </div>
      </Show>

      <div class="option-analytics">
        <div class="panel payoff-panel">
          <div class="panel-heading">
            <div>
              <span class="eyebrow">PAYOFF</span>
              <h2>组合到期损益</h2>
            </div>
            <span class="muted">{selected().length} 个合约</span>
          </div>
          {selected().length === 0 ? (
            <div class="empty-state">在 T 型报价中勾选期权以生成曲线</div>
          ) : (
            <div class="payoff-chart">
              <svg viewBox="0 0 640 180" preserveAspectRatio="none">
                <line x1="10" y1="90" x2="630" y2="90" class="axis-zero" />
                <path d={payoffPath()} class="payoff-line" />
              </svg>
              <div class="payoff-legend">
                <For each={selected()}>
                  {(item) => (
                    <button type="button" onClick={() => toggleOption(item)}>
                      {item.instrument_id} ×
                    </button>
                  )}
                </For>
              </div>
            </div>
          )}
        </div>
        <div class="panel selected-chart">
          <div class="panel-heading">
            <div>
              <span class="eyebrow">OPTION K-LINE</span>
              <h2>{firstSelected()?.instrument_id ?? "选中期权"}</h2>
            </div>
            <span class="muted">1m</span>
          </div>
          {optionBars().length > 0 ? (
            <div class="mini-chart">
              <KLineChart bars={optionBars()} last={optionBars()[optionBars().length - 1]} symbol={firstSelected()?.instrument_id ?? ""} theme={props.theme} />
            </div>
          ) : (
            <div class="empty-state">勾选一个期权查看 K 线</div>
          )}
        </div>
        <div class="panel selected-chart">
          <div class="panel-heading">
            <div>
              <span class="eyebrow">UNDERLYING K-LINE</span>
              <h2>{chain()?.underlying ?? "标的合约"}</h2>
            </div>
            <span class="muted">1m</span>
          </div>
          {underlyingBars().length > 0 ? (
            <div class="mini-chart">
              <KLineChart bars={underlyingBars()} last={underlyingBars()[underlyingBars().length - 1]} symbol={chain()?.underlying ?? ""} theme={props.theme} />
            </div>
          ) : (
            <div class="empty-state">没有标的 K 线</div>
          )}
        </div>
      </div>

      <div class="option-greeks-panel">
        <div class="panel-heading compact">
          <div>
            <span class="eyebrow">GREEKS</span>
            <h2>{firstSelected()?.instrument_id ?? "选中期权"}</h2>
          </div>
          <span class="muted">{analyticsError() || `ATM ±6 档 · ${model() === "american" ? "CRR 美式" : "BS 欧式"}理论值`}</span>
        </div>
        <div class="greek-strip">
          <For each={[
            ["DELTA", analyticsBySymbol().get(firstSelected()?.instrument_id ?? "")?.greeks.delta],
            ["GAMMA", analyticsBySymbol().get(firstSelected()?.instrument_id ?? "")?.greeks.gamma],
            ["VEGA", analyticsBySymbol().get(firstSelected()?.instrument_id ?? "")?.greeks.vega],
            ["THETA", analyticsBySymbol().get(firstSelected()?.instrument_id ?? "")?.greeks.theta],
            ["RHO", analyticsBySymbol().get(firstSelected()?.instrument_id ?? "")?.greeks.rho],
            [
              "IV",
              analyticsBySymbol().get(firstSelected()?.instrument_id ?? "")?.implied_volatility ??
                undefined,
            ],
          ]}>
            {(entry) => (
              <div>
                <span>{entry[0]}</span>
                <strong class="mono">
                  {typeof entry[1] === "number" ? entry[1].toFixed(4) : "—"}
                </strong>
              </div>
            )}
          </For>
        </div>
      </div>

      <div class="option-footnote">
        <span>勾选两侧期权后，组合损益按买入 1 手、到期内在价值减权利金估算。</span>
        <span class="mono">行情来自 /api/stream · 曲面模型 {model() === "american" ? "CRR" : "BS"} · 步数 {steps()}</span>
      </div>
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
