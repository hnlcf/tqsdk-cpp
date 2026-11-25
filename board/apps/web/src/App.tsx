import {
  Match,
  Show,
  Switch,
  createEffect,
  createMemo,
  createSignal,
  onCleanup,
  onMount,
  untrack,
} from "solid-js";
import { getInstruments, type KlineAdjust, type Quote } from "./api/client";
import Topbar from "./components/Topbar";
import WatchlistPanel from "./components/WatchlistPanel";
import ChartPanel, { type PeriodOption } from "./components/ChartPanel";
import ChartGrid from "./components/ChartGrid";
import OrderTicketPanel from "./components/OrderTicketPanel";
import OrderBookPanel from "./components/OrderBookPanel";
import QuoteSnapshotPanel from "./components/QuoteSnapshotPanel";
import TradeTapePanel, { type TapeRow } from "./components/TradeTapePanel";
import TradingTables from "./components/TradingTables";
import FuturesPage from "./pages/FuturesPage";
import OptionsPage from "./pages/OptionsPage";
import OpsPage from "./pages/OpsPage";
import ConnectionSettings from "./components/ConnectionSettings";
import { useWasmIndicators } from "./hooks/useWasmIndicators";
import { finite, formatMoney, priceDecimals } from "./lib/format";
import { mergeQuoteMap } from "./lib/quotes";
import { playFeedbackSound } from "./lib/feedback";
import { currentConnection } from "./lib/connection";
import { useWorkspaceLayout } from "./hooks/useWorkspaceLayout";
import { useMarketStream } from "./hooks/useMarketStream";
import { useChartData } from "./hooks/useChartData";
import { useTradingSession } from "./hooks/useTradingSession";
import {
  createWatchlistGroup,
  readBottomPanelOpen,
  readChartGrid,
  readChartMode,
  readDensity,
  readFocusMode,
  readGridSymbols,
  readPeriod,
  readSelected,
  readTheme,
  readWatchlists,
  saveBottomPanelOpen,
  saveChartGrid,
  saveChartMode,
  saveDensity,
  saveFocusMode,
  saveGridSymbols,
  savePeriod,
  saveSelected,
  saveTheme,
  saveWatchlists,
  type Theme,
  type View,
  type WatchlistGroup,
} from "./lib/storage";
import {
  fallbackVolumeMultiple,
  instrumentName,
  normalizeInstrumentId,
  searchFallbackInstruments,
} from "./lib/instruments";

const PERIODS: PeriodOption[] = [
  { id: "1m", label: "1m", durationNs: 60_000_000_000 },
  { id: "5m", label: "5m", durationNs: 300_000_000_000 },
  { id: "15m", label: "15m", durationNs: 900_000_000_000 },
  { id: "30m", label: "30m", durationNs: 1_800_000_000_000 },
  { id: "1h", label: "1h", durationNs: 3_600_000_000_000 },
  { id: "2h", label: "2h", durationNs: 7_200_000_000_000 },
  { id: "4h", label: "4h", durationNs: 14_400_000_000_000 },
  { id: "1d", label: "1d", durationNs: 86_400_000_000_000 },
  { id: "3d", label: "3d", durationNs: 259_200_000_000_000 },
  { id: "1w", label: "1w", durationNs: 604_800_000_000_000 },
];
const TRADING_TOPICS = ["account", "orders", "trades", "positions"];

function initialView(): View {
  const query = new URLSearchParams(window.location.search).get("view");
  return query === "futures" || query === "options" || query === "ops" ? query : "terminal";
}

export default function App() {
  const initialWatchlists = readWatchlists();
  const [view, setView] = createSignal<View>(initialView());
  const [theme, setTheme] = createSignal<Theme>(readTheme());
  const [density, setDensity] = createSignal<"standard" | "compact">(readDensity());
  const [focusMode, setFocusMode] = createSignal(readFocusMode());
  const [chartGrid, setChartGrid] = createSignal<"1x1" | "2x2" | "2x4">(readChartGrid());
  const { layout, preset, presets, applyPreset, startResize, startRailResize } =
    useWorkspaceLayout();
  const [watchlistGroups, setWatchlistGroups] = createSignal<WatchlistGroup[]>(
    initialWatchlists.groups,
  );
  const [activeListId, setActiveListId] = createSignal(initialWatchlists.activeId);
  const [selected, setSelected] = createSignal(readSelected());
  const [period, setPeriod] = createSignal(readPeriod());
  const [chartMode, setChartMode] = createSignal<"kline" | "time">(readChartMode());
  const [adjustMode, setAdjustMode] = createSignal<KlineAdjust>("none");

  const [quotes, setQuotes] = createSignal<Record<string, Quote>>({});
  const [selectedAccount, setSelectedAccount] = createSignal("default");
  const [streamStatus, setStreamStatus] =
    createSignal<"connecting" | "online" | "offline">("connecting");
  const [streamReady, setStreamReady] = createSignal(false);
  const [tape, setTape] = createSignal<TapeRow[]>([]);
  const [ticketPrice, setTicketPrice] = createSignal(0);
  const [ticketSideHint, setTicketSideHint] = createSignal<"BUY" | "SELL" | "">("");
  const [toast, setToast] = createSignal<{
    id: number;
    message: string;
    tone: "info" | "success" | "error";
  }>();
  const [connectionOpen, setConnectionOpen] = createSignal(false);
  const [bottomPanelOpen, setBottomPanelOpen] = createSignal(readBottomPanelOpen());

  let loadGeneration = 0;
  let tapeSequence = 0;
  let priceSymbol = "";
  let rightRailRef: HTMLDivElement | undefined;
  const lastVolume = new Map<string, number>();
  const lastPrice = new Map<string, number>();

  const activeGroup = createMemo(
    () => watchlistGroups().find((group) => group.id === activeListId()) ?? watchlistGroups()[0],
  );
  const watchlist = createMemo(() => activeGroup()?.symbols ?? []);
  const selectedQuote = createMemo(() => quotes()[selected()]);
  const decimals = createMemo(() => priceDecimals(selectedQuote(), 2));
  const periodDuration = createMemo(
    () => PERIODS.find((item) => item.id === period())?.durationNs ?? 60_000_000_000,
  );
  const activeDuration = createMemo(() =>
    chartMode() === "time" ? 60_000_000_000 : periodDuration(),
  );
  const chartAdjust = createMemo<KlineAdjust>(() => {
    if (chartMode() !== "kline" || period() !== "1d" || !selected().startsWith("KQ.m@")) return "none";
    return adjustMode();
  });
  const chartData = useChartData({
    symbol: selected,
    duration: activeDuration,
    adjust: chartAdjust,
    onQuote: (symbol, quote) =>
      setQuotes((previous) => mergeQuoteMap(previous, { [symbol]: quote })),
    onError: notify,
  });
  const chartBars = chartData.chartBars;
  const loadOlderKline = chartData.loadOlder;
  const loadingOlderKline = chartData.loadingOlder;
  const hasOlderKline = chartData.hasOlderHistory;
  const GRID_CELLS = 8;
  const [gridSymbols, setGridSymbols] = createSignal<string[]>(readGridSymbols());
  const gridCellCount = createMemo(() => (chartGrid() === "2x4" ? 8 : chartGrid() === "2x2" ? 4 : 1));
  const gridCellSymbols = createMemo(() => {
    const saved = gridSymbols();
    const fallback = watchlist();
    return Array.from({ length: GRID_CELLS }, (_, index) =>
      saved[index] || fallback[index] || selected(),
    );
  });
  const gridChartData = Array.from({ length: GRID_CELLS }, (_, index) =>
    useChartData({
      symbol: () => gridCellSymbols()[index] ?? selected(),
      duration: activeDuration,
      adjust: () => "none",
      enabled: () => chartGrid() !== "1x1" && index < gridCellCount(),
      onQuote: (symbol, quote) =>
        setQuotes((previous) => mergeQuoteMap(previous, { [symbol]: quote })),
      onError: () => {},
    }),
  );
  const gridCells = createMemo(() =>
    gridCellSymbols()
      .slice(0, gridCellCount())
      .map((symbol, index) => ({
        symbol,
        quote: quotes()[symbol],
        bars: gridChartData[index].chartBars(),
        decimals: priceDecimals(quotes()[symbol], 2),
      })),
  );
  function changeGridSymbol(index: number, symbol: string) {
    setGridSymbols((previous) => {
      const next = [...gridCellSymbols()];
      next[index] = symbol;
      return next;
    });
    setSelected(symbol);
  }
  const trading = useTradingSession({
    account: selectedAccount,
    setAccount: setSelectedAccount,
    symbol: selected,
    streamStatus,
    notify,
    onOrderError: (message) => {
      notify(message, "error");
      playFeedbackSound("error");
    },
  });
  const {
    ready,
    accounts,
    account,
    positions,
    orders,
    trades,
    tradingReady,
    applyTradeData,
    submitTicket,
    preflightTicket,
    cancelLiveOrder,
    cancelAllOrders,
    flattenPositions,
    reversePosition,
    rollPosition,
  } = trading;
  const {
    series: wasmSeries,
    plugins: wasmPlugins,
    updateParams: updateWasmParams,
    setEnabled: setWasmEnabled,
    updateOutput: updateWasmOutput,
  } = useWasmIndicators(chartBars, () => `${selected()}|${activeDuration()}`);
  const liveFloatProfit = createMemo(() => {
    let total = 0;
    for (const row of Object.values(positions())) {
      const quote = quotes()[row.instrument_id];
      const last = finite(quote?.last_price) ? quote.last_price : row.last_price;
      const long = row.volume_long ?? 0;
      const short = row.volume_short ?? 0;
      const longOpen = row.open_price_long ?? row.position_price_long;
      const shortOpen = row.open_price_short ?? row.position_price_short;
      const multiplier =
        (finite(row.volume_multiple) && row.volume_multiple > 0
          ? row.volume_multiple
          : finite(quote?.volume_multiple) && quote.volume_multiple > 0
            ? quote.volume_multiple
            : fallbackVolumeMultiple(row.instrument_id)) || 1;
      if (finite(last) && (long === 0 || finite(longOpen)) && (short === 0 || finite(shortOpen))) {
        total += finite(longOpen) ? (last - longOpen) * long * multiplier : 0;
        total += finite(shortOpen) ? (shortOpen - last) * short * multiplier : 0;
      } else {
        total +=
          (row.float_profit_long ?? 0) + (row.float_profit_short ?? 0) || row.float_profit || 0;
      }
    }
    return total;
  });
  const displayAccount = createMemo(() => {
    const current = account();
    if (!current) return current;
    const hasPositions = Object.keys(positions()).length > 0;
    if (!hasPositions) return current;
    const floatProfit = liveFloatProfit();
    const equity =
      finite(current.balance) && finite(current.float_profit)
        ? current.balance - current.float_profit + floatProfit
        : current.balance;
    return { ...current, balance: equity, float_profit: floatProfit };
  });

  let toastSequence = 0;
  let toastTimer: number | undefined;
  function notify(
    message: string,
    tone: "info" | "success" | "error" = "info",
  ) {
    if (!message) return;
    window.clearTimeout(toastTimer);
    const id = ++toastSequence;
    setToast({ id, message, tone });
    toastTimer = window.setTimeout(() => {
      setToast((current) => (current?.id === id ? undefined : current));
    }, 4200);
  }
  onCleanup(() => window.clearTimeout(toastTimer));

  function recordTape(symbol: string, quote: Quote) {
    const previousVolume = lastVolume.get(symbol);
    const previousPrice = lastPrice.get(symbol);
    if (finite(quote.volume)) lastVolume.set(symbol, quote.volume);
    if (finite(quote.last_price)) lastPrice.set(symbol, quote.last_price);
    if (symbol !== selected() || !finite(quote.volume) || !finite(quote.last_price)) return;
    if (previousVolume === undefined || quote.volume <= previousVolume || quote.last_price <= 0) {
      return;
    }
    const side: "BUY" | "SELL" =
      previousPrice === undefined || quote.last_price >= previousPrice ? "BUY" : "SELL";
    const row: TapeRow = {
      id: ++tapeSequence,
      time: new Date().toLocaleTimeString("zh-CN", { hour12: false }),
      price: quote.last_price,
      volume: quote.volume - previousVolume,
      side,
    };
    setTape((previous) => [row, ...previous].slice(0, 80));
  }

  function popoutTerminal() {
    const url = new URL(window.location.href);
    url.searchParams.set("symbol", selected());
    url.searchParams.set("view", "terminal");
    if (theme() === "light") url.searchParams.set("theme", "light");
    else url.searchParams.delete("theme");
    window.open(url.toString(), "_blank", "noopener,noreferrer,width=1280,height=900");
  }

  function selectSymbol(symbol: string) {
    setSelected(symbol);
    setView("terminal");
  }

  function updateActiveGroup(updater: (symbols: string[]) => string[]) {
    setWatchlistGroups((groups) =>
      groups.map((group) =>
        group.id === activeListId() ? { ...group, symbols: updater(group.symbols) } : group,
      ),
    );
  }

  function addSymbol(input: string) {
    const symbol = normalizeInstrumentId(input);
    if (!symbol) return;
    if (!symbol.includes(".")) {
      notify("请输入带交易所的合约，例如 SHFE.rb2701");
      return;
    }
    updateActiveGroup((symbols) => (symbols.includes(symbol) ? symbols : [...symbols, symbol]));
    selectSymbol(symbol);
  }

  function removeSymbol(symbol: string) {
    const current = watchlist();
    if (current.length <= 1) {
      notify("自选列表至少保留一个合约");
      return;
    }
    updateActiveGroup((symbols) => symbols.filter((item) => item !== symbol));
    if (symbol === selected()) setSelected(current.find((item) => item !== symbol) ?? current[0]);
  }

  function moveSymbol(symbol: string, direction: -1 | 1) {
    updateActiveGroup((symbols) => {
      const index = symbols.indexOf(symbol);
      const target = index + direction;
      if (index < 0 || target < 0 || target >= symbols.length) return symbols;
      const next = symbols.slice();
      [next[index], next[target]] = [next[target], next[index]];
      return next;
    });
  }

  function reorderSymbol(source: string, target: string) {
    if (source === target) return;
    updateActiveGroup((symbols) => {
      const from = symbols.indexOf(source);
      const to = symbols.indexOf(target);
      if (from < 0 || to < 0) return symbols;
      const next = symbols.slice();
      const [moved] = next.splice(from, 1);
      next.splice(to, 0, moved);
      return next;
    });
  }

  function toggleBottomPanel() {
    const next = !bottomPanelOpen();
    setBottomPanelOpen(next);
    saveBottomPanelOpen(next);
  }

  function selectWatchlistGroup(id: string) {
    setActiveListId(id);
    const next = watchlistGroups().find((group) => group.id === id);
    if (next?.symbols.length) setSelected(next.symbols[0]);
  }

  function addWatchlistGroup(name: string) {
    const group = createWatchlistGroup(name);
    setWatchlistGroups((groups) => [...groups, group]);
    setActiveListId(group.id);
  }

  function renameWatchlistGroup(id: string, name: string) {
    const nextName = name.trim();
    if (!nextName) return;
    setWatchlistGroups((groups) =>
      groups.map((group) => (group.id === id ? { ...group, name: nextName } : group)),
    );
  }

  function removeWatchlistGroup(id: string) {
    const groups = watchlistGroups();
    if (groups.length <= 1) {
      notify("至少保留一个自选列表");
      return;
    }
    const next = groups.filter((group) => group.id !== id);
    setWatchlistGroups(next);
    if (activeListId() === id) setActiveListId(next[0].id);
  }

  async function searchInstruments(query: string) {
    const value = query.trim();
    if (value.length < 1) return [];
    try {
      const response = await getInstruments({ q: value, limit: 8 });
      if (response.instruments.length > 0) {
        return response.instruments.map((item) => ({
          symbol: item.instrument_id,
          name: item.name || instrumentName(item.instrument_id),
          exchange: item.exchange_id,
        }));
      }
    } catch {
      // node catalog may still be downloading; fall through to local search
    }
    return searchFallbackInstruments(value);
  }

  const marketStream = useMarketStream({
    enabled: streamReady,
    account: selectedAccount,
    onStatus: (status, account) => {
      if (account === selectedAccount()) setStreamStatus(status);
    },
    onQuote: (next) => {
      setQuotes((previous) => mergeQuoteMap(previous, next));
      for (const [symbol, quote] of Object.entries(next)) recordTape(symbol, quote);
    },
    onTradeData: (data, snapshot, account) => {
      if (account !== selectedAccount()) return;
      applyTradeData(data, snapshot);
    },
    onKline: (symbol, duration, payload) => {
      chartData.applyKline(symbol, duration, payload);
      for (const data of gridChartData) data.applyKline(symbol, duration, payload);
    },
  });

  onMount(() => {
    setStreamReady(true);
  });

  onMount(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!event.altKey || event.ctrlKey || event.metaKey) return;
      const target = event.target as HTMLElement | null;
      if (target && ["INPUT", "TEXTAREA", "SELECT"].includes(target.tagName)) return;
      const key = event.key.toLowerCase();
      if (key === "d") {
        event.preventDefault();
        setDensity((value) => (value === "compact" ? "standard" : "compact"));
      } else if (key === "f") {
        event.preventDefault();
        setFocusMode((value) => !value);
      } else if (key === "g") {
        event.preventDefault();
        setChartGrid((value) => (value === "1x1" ? "2x2" : value === "2x2" ? "2x4" : "1x1"));
      }
    };
    window.addEventListener("keydown", onKeyDown);
    onCleanup(() => window.removeEventListener("keydown", onKeyDown));
  });

  createEffect(() => {
    if (!streamReady()) return;
    selectedAccount();
    const gridSymbolsForStream =
      chartGrid() === "1x1" ? [] : gridCellSymbols().slice(0, gridCellCount());
    const symbols = [
      ...new Set([...watchlist(), selected(), ...gridSymbolsForStream, ...Object.keys(positions())]),
    ];
    const klines = [
      { symbol: selected(), duration_ns: activeDuration(), view_width: 600 },
      ...gridSymbolsForStream
        .filter((symbol) => symbol !== selected())
        .map((symbol) => ({ symbol, duration_ns: activeDuration(), view_width: 300 })),
    ];
    marketStream.setSubscription(symbols, klines, TRADING_TOPICS);
  });

  createEffect(() => {
    const symbol = selected();
    const duration = activeDuration();
    untrack(() => {
      setTape([]);
      lastVolume.clear();
      lastPrice.clear();
    });
  });

  createEffect(() => {
    const symbol = selected();
    const quote = quotes()[symbol];
    if (priceSymbol !== symbol) {
      priceSymbol = symbol;
      setTicketPrice(finite(quote?.last_price) ? quote.last_price : 0);
    } else if (!(untrack(() => ticketPrice()) > 0) && finite(quote?.last_price)) {
      setTicketPrice(quote.last_price);
    }
  });

  createEffect(() => {
    selected();
    setTicketSideHint("");
  });

  createEffect(() => {
    document.documentElement.dataset.theme = theme();
    document.documentElement.dataset.density = density();
    saveTheme(theme());
    saveDensity(density());
    saveFocusMode(focusMode());
    saveChartGrid(chartGrid());
  });

  createEffect(() => {
    saveWatchlists(watchlistGroups(), activeListId());
  });

  createEffect(() => {
    saveSelected(selected());
  });

  createEffect(() => {
    saveGridSymbols(gridSymbols());
  });

  createEffect(() => {
    savePeriod(period());
  });

  createEffect(() => {
    saveChartMode(chartMode());
  });

  createEffect(() => {
    const url = new URL(window.location.href);
    if (view() === "terminal") url.searchParams.delete("view");
    else url.searchParams.set("view", view());
    if (theme() === "dark") url.searchParams.delete("theme");
    else url.searchParams.set("theme", theme());
    window.history.replaceState(null, "", url);
  });

  return (
    <div class={`terminal view-${view()} ${focusMode() ? "focus-mode" : ""}`}>
      <Topbar
        view={view()}
        theme={theme()}
        accounts={accounts()}
        selectedAccount={selectedAccount()}
        density={density()}
        focusMode={focusMode()}
        chartGrid={chartGrid()}
        layoutPreset={preset()}
        layoutPresets={Object.entries(presets).map(([value, preset]) => ({
          value,
          label: preset.label,
          description: preset.description,
        }))}
        connectionHost={currentConnection().host}
        onConnection={() => setConnectionOpen(true)}
        onLayoutPreset={(value) => {
          if (value !== "custom") applyPreset(value as keyof typeof presets);
        }}
        onDensity={() => setDensity((value) => (value === "compact" ? "standard" : "compact"))}
        onFocus={() => setFocusMode((value) => !value)}
        onGrid={setChartGrid}
        onAccount={setSelectedAccount}
        onView={setView}
        onTheme={() => setTheme(theme() === "dark" ? "light" : "dark")}
      />

      <Switch>
        <Match when={view() === "terminal"}>
          <main
            class="workspace"
            style={`--watchlist-width:${layout().watchlistWidth}px;--right-rail-width:${layout().rightRailWidth}px`}
          >
            <WatchlistPanel
              groups={watchlistGroups()}
              activeId={activeListId()}
              symbols={watchlist()}
              quotes={quotes()}
              selected={selected()}
              onSelect={selectSymbol}
              onSelectGroup={selectWatchlistGroup}
              onAddGroup={addWatchlistGroup}
              onRenameGroup={renameWatchlistGroup}
              onRemoveGroup={removeWatchlistGroup}
              onAdd={addSymbol}
              onRemove={removeSymbol}
              onMove={moveSymbol}
              onReorder={reorderSymbol}
              onSearch={searchInstruments}
            />
            <div
              class="panel-resizer vertical"
              title="拖动调整自选列表宽度"
              onPointerDown={(event) => startResize("watchlist", event)}
            />
            <Show
              when={chartGrid() === "1x1"}
              fallback={
                <ChartGrid
                  grid={chartGrid() as "2x2" | "2x4"}
                  cells={gridCells()}
                  watchlist={watchlist()}
                  mode={chartMode()}
                  period={period()}
                  periods={PERIODS}
                  onPeriod={(next) => {
                    setPeriod(next);
                    setChartMode("kline");
                  }}
                  onMode={setChartMode}
                  periodLabel={chartMode() === "time" ? "分时" : period().toUpperCase()}
                  theme={theme()}
                  selected={selected()}
                  onSelect={selectSymbol}
                  onChangeSymbol={changeGridSymbol}
                  hasOlderHistory={(index) =>
                    gridChartData[index]?.hasOlderHistory() ?? false
                  }
                  loadingOlder={(index) => gridChartData[index]?.loadingOlder() ?? false}
                  onLoadOlder={(index) => {
                    void gridChartData[index]?.loadOlder();
                  }}
                />
              }
            >
              <ChartPanel
                symbol={selected()}
                quote={selectedQuote()}
                bars={chartBars()}
                period={period()}
                periods={PERIODS}
                mode={chartMode()}
                theme={theme()}
                decimals={decimals()}
                wasmSeries={wasmSeries()}
                wasmPlugins={wasmPlugins()}
                onWasmParams={updateWasmParams}
                onWasmEnabled={setWasmEnabled}
                onWasmOutput={updateWasmOutput}
                onPeriod={(next) => {
                  setPeriod(next);
                  setChartMode("kline");
                }}
                onMode={setChartMode}
                continuousMain={selected().startsWith("KQ.m@")}
                adjust={chartAdjust()}
                onAdjust={setAdjustMode}
                onPopout={popoutTerminal}
                hasOlderHistory={hasOlderKline()}
                loadingOlder={loadingOlderKline()}
                onLoadOlder={() => void loadOlderKline()}
              />
            </Show>
            <div
              class="panel-resizer vertical"
              title="拖动调整右侧栏宽度"
              onPointerDown={(event) => startResize("rightRail", event)}
            />
            <div
              class="right-rail"
              ref={rightRailRef}
              style={
                `--rail-quote-weight:${layout().rightRailWeights[0]};` +
                `--rail-tape-weight:${layout().rightRailWeights[1]};` +
                `--rail-depth-weight:${layout().rightRailWeights[2]}`
              }
            >
              <QuoteSnapshotPanel quote={selectedQuote()} decimals={decimals()} />
              <div
                class="panel-resizer horizontal rail-resizer"
                title="拖动调整行情信息高度"
                onPointerDown={(event) =>
                  startRailResize(0, event, rightRailRef?.clientHeight ?? 0)
                }
              />
              <TradeTapePanel rows={tape()} decimals={decimals()} />
              <div
                class="panel-resizer horizontal rail-resizer"
                title="拖动调整分笔成交高度"
                onPointerDown={(event) =>
                  startRailResize(1, event, rightRailRef?.clientHeight ?? 0)
                }
              />
              <OrderBookPanel
                quote={selectedQuote()}
                decimals={decimals()}
                onPrice={(price, side) => {
                  setTicketPrice(price);
                  setTicketSideHint(side);
                }}
              />
            </div>
          </main>

          <section
            class={`bottom-desk ${bottomPanelOpen() ? "" : "collapsed"}`}
            style={`--trade-desk-height:${layout().tradeDeskHeight}px`}
          >
            <Show when={bottomPanelOpen()}>
              <div
                class="panel-resizer horizontal trade-desk-resizer"
                title="拖动调整交易面板高度"
                onPointerDown={(event) => startResize("tradeDesk", event)}
              />
            </Show>
            <div class="bottom-desk-head">
              <button
                type="button"
                class="bottom-desk-toggle"
                aria-expanded={bottomPanelOpen()}
                onClick={toggleBottomPanel}
              >
                <span class={`panel-caret ${bottomPanelOpen() ? "open" : ""}`} />
                <strong>交易面板</strong>
                <span>{bottomPanelOpen() ? "收起" : "展开"}</span>
              </button>
              <span class="bottom-desk-meta">
                权益 {formatMoney(displayAccount()?.balance)}
              </span>
            </div>
            <Show when={bottomPanelOpen()}>
              <div class="trade-desk-body">
                <div class="trading-area">
                  <TradingTables
                    account={displayAccount()}
                    positions={positions()}
                    quotes={quotes()}
                    orders={orders()}
                    trades={trades()}
                    selected={selected()}
                    ready={tradingReady()}
                    density={density()}
                    onCancel={cancelLiveOrder}
                    onCancelAll={cancelAllOrders}
                    onFlatten={flattenPositions}
                    onReverse={reversePosition}
                    onRoll={rollPosition}
                    onSelect={selectSymbol}
                  />
                </div>
                <div class="trade-desk-ticket">
                  <OrderTicketPanel
                    symbol={selected()}
                    quote={selectedQuote()}
                    account={account()}
                    accountId={selectedAccount()}
                    position={positions()[selected()]}
                    ready={tradingReady()}
                    decimals={decimals()}
                    price={ticketPrice()}
                    onPriceChange={setTicketPrice}
                    sideHint={ticketSideHint()}
                    onSubmit={submitTicket}
                    onPreflight={preflightTicket}
                    onFeedback={notify}
                  />
                </div>
              </div>
            </Show>
          </section>
        </Match>
        <Match when={view() === "futures"}>
          <FuturesPage onSelect={addSymbol} />
        </Match>
        <Match when={view() === "options"}>
          <OptionsPage theme={theme()} density={density()} />
        </Match>
        <Match when={view() === "ops"}>
          <OpsPage />
        </Match>
      </Switch>

      <ConnectionSettings open={connectionOpen()} onClose={() => setConnectionOpen(false)} />

      <Show when={toast()}>
        {(current) => (
          <div class={`toast toast-${current().tone}`} role="status" aria-live="polite">
            {current().message}
          </div>
        )}
      </Show>

      <footer class="footer">
        <div class="footer-status">
          <span class={`status-dot ${streamStatus() === "online" ? "live" : "offline"}`} />
          <span>
            {streamStatus() === "online"
              ? "行情在线"
              : streamStatus() === "connecting"
                ? "连接中"
                : "已断开"}
          </span>
          <Show when={streamStatus() !== "online"}>
            <span class="stream-reconnect" role="status" aria-live="polite">
              {streamStatus() === "connecting"
                ? "正在连接行情…"
                : "行情已断开，自动重连中…"}
            </span>
          </Show>
          <span class="footer-divider" />
          <span>TD {ready()?.td?.phase ?? "unknown"}</span>
          <Show when={ready()?.td?.expected_disconnect}>
            <span class="warning-pill">结算预期断线</span>
          </Show>
          <span
            class={`source-badge ${
              Boolean(ready()?.ready) && streamStatus() === "online" ? "live" : ""
            }`}
          >
            {Boolean(ready()?.ready) && streamStatus() === "online" ? "LIVE" : "READONLY"}
          </span>
        </div>
        <div class="footer-account">
          <span>
            <small>权益</small>
            <strong>{formatMoney(displayAccount()?.balance)}</strong>
          </span>
          <span>
            <small>可用</small>
            <strong>{formatMoney(displayAccount()?.available)}</strong>
          </span>
          <span>
            <small>保证金</small>
            <strong>{formatMoney(displayAccount()?.margin)}</strong>
          </span>
          <span class={(displayAccount()?.float_profit ?? 0) >= 0 ? "positive" : "negative"}>
            <small>浮动盈亏</small>
            <strong>{formatMoney(displayAccount()?.float_profit)}</strong>
          </span>
        </div>
      </footer>
    </div>
  );
}
