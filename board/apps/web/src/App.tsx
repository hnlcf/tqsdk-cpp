import {
  Match,
  Show,
  Switch,
  createEffect,
  createMemo,
  createSignal,
  onCleanup,
  onMount,
} from "solid-js";
import { getInstruments, type Quote } from "./api/client";
import ChartGrid from "./components/ChartGrid";
import ChartPanel, { type PeriodOption } from "./components/ChartPanel";
import ConnectionSettings from "./components/ConnectionSettings";
import Topbar from "./components/Topbar";
import WatchlistPanel from "./components/WatchlistPanel";
import AppFooter from "./components/terminal/AppFooter";
import BottomDesk from "./components/terminal/BottomDesk";
import RightRail from "./components/terminal/RightRail";
import { useChartData } from "./hooks/useChartData";
import { useMarketStream } from "./hooks/useMarketStream";
import { useTapeFeed } from "./hooks/useTapeFeed";
import { useTerminalPreferences } from "./hooks/useTerminalPreferences";
import { useTradingSession } from "./hooks/useTradingSession";
import { useWasmIndicators } from "./hooks/useWasmIndicators";
import { useWatchlists } from "./hooks/useWatchlists";
import { useWorkspaceLayout } from "./hooks/useWorkspaceLayout";
import { displayAccount as computeDisplayAccount } from "./lib/accountValuation";
import { currentConnection } from "./lib/connection";
import { playFeedbackSound } from "./lib/feedback";
import { finite, priceDecimals } from "./lib/format";
import { instrumentName, searchFallbackInstruments } from "./lib/instruments";
import { buildPositionLines } from "./lib/positionLines";
import { mergeQuoteMap } from "./lib/quotes";
import {
  readBottomPanelOpen,
  readGridSymbols,
  saveBottomPanelOpen,
  saveGridSymbols,
} from "./lib/storage";
import AdminPage from "./pages/AdminPage";
import FuturesPage from "./pages/FuturesPage";
import OptionsPage from "./pages/OptionsPage";
import OpsPage from "./pages/OpsPage";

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
const GRID_CELLS = 8;

export default function App() {
  const {
    view,
    setView,
    theme,
    setTheme,
    density,
    setDensity,
    focusMode,
    setFocusMode,
    chartGrid,
    setChartGrid,
    selected,
    setSelected,
    period,
    setPeriod,
    chartMode,
    setChartMode,
    adjustMode,
    setAdjustMode,
  } = useTerminalPreferences();
  const { layout, preset, presets, applyPreset, startResize, startRailResize } =
    useWorkspaceLayout();

  const [quotes, setQuotes] = createSignal<Record<string, Quote>>({});
  const [selectedAccount, setSelectedAccount] = createSignal("default");
  const [streamStatus, setStreamStatus] =
    createSignal<"connecting" | "online" | "offline">("connecting");
  const [streamReady, setStreamReady] = createSignal(false);
  const [toast, setToast] = createSignal<{
    id: number;
    message: string;
    tone: "info" | "success" | "error";
  }>();
  const [connectionOpen, setConnectionOpen] = createSignal(false);
  const [bottomPanelOpen, setBottomPanelOpen] = createSignal(readBottomPanelOpen());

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

  const {
    groups: watchlistGroups,
    activeId: activeListId,
    symbols: watchlist,
    addSymbol,
    removeSymbol,
    moveSymbol,
    reorderSymbol,
    selectGroup: selectWatchlistGroup,
    addGroup: addWatchlistGroup,
    renameGroup: renameWatchlistGroup,
    removeGroup: removeWatchlistGroup,
  } = useWatchlists({ selected, onSelect: selectSymbol, notify });

  const selectedQuote = createMemo(() => quotes()[selected()]);
  const decimals = createMemo(() => priceDecimals(selectedQuote(), 2));
  const periodDuration = createMemo(
    () => PERIODS.find((item) => item.id === period())?.durationNs ?? 60_000_000_000,
  );
  const activeDuration = createMemo(() =>
    chartMode() === "time" ? 60_000_000_000 : periodDuration(),
  );
  const chartAdjust = createMemo(() => {
    if (chartMode() !== "kline" || period() !== "1d" || !selected().startsWith("KQ.m@")) {
      return "none";
    }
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
  const [gridSymbols, setGridSymbols] = createSignal<string[]>(readGridSymbols());
  const gridCellCount = createMemo(() =>
    chartGrid() === "2x4" ? 8 : chartGrid() === "2x2" ? 4 : 1,
  );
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

  const selectedPosition = createMemo(() => positions()[selected()]);
  const chartPositionLines = createMemo(() => {
    const quote = selectedQuote();
    const markPrice =
      finite(quote?.last_price) && quote.last_price > 0
        ? quote.last_price
        : chartBars().at(-1)?.close;
    return buildPositionLines({
      position: selectedPosition(),
      markPrice,
      volumeMultiple:
        quote?.volume_multiple ?? selectedPosition()?.volume_multiple ?? undefined,
      decimals: decimals(),
    });
  });
  const {
    series: wasmSeries,
    plugins: wasmPlugins,
    updateParams: updateWasmParams,
    setEnabled: setWasmEnabled,
    updateOutput: updateWasmOutput,
  } = useWasmIndicators(chartBars, () => `${selected()}|${activeDuration()}`);

  const displayAccount = createMemo(() =>
    computeDisplayAccount(account(), positions(), quotes()),
  );

  function popoutTerminal() {
    const url = new URL(window.location.href);
    url.searchParams.set("symbol", selected());
    url.searchParams.set("view", "terminal");
    if (theme() === "light") url.searchParams.set("theme", "light");
    else url.searchParams.delete("theme");
    window.open(url.toString(), "_blank", "noopener,noreferrer,width=1280,height=900");
  }

  function selectSymbol(symbol: string, navigate = true) {
    setSelected(symbol);
    if (navigate) setView("terminal");
  }

  function toggleBottomPanel() {
    const next = !bottomPanelOpen();
    setBottomPanelOpen(next);
    saveBottomPanelOpen(next);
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

  const tapeFeed = useTapeFeed(selected, quotes);

  const marketStream = useMarketStream({
    enabled: streamReady,
    account: selectedAccount,
    onStatus: (status, account) => {
      if (account === selectedAccount()) setStreamStatus(status);
    },
    onQuote: (next) => {
      setQuotes((previous) => mergeQuoteMap(previous, next));
      for (const [symbol, quote] of Object.entries(next)) tapeFeed.recordTape(symbol, quote);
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
    saveGridSymbols(gridSymbols());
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
        layoutPresets={Object.entries(presets).map(([value, item]) => ({
          value,
          label: item.label,
          description: item.description,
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
                positionLines={chartPositionLines()}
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
            <RightRail
              quote={selectedQuote()}
              decimals={decimals()}
              tape={tapeFeed.tape()}
              weights={layout().rightRailWeights}
              onResize={startRailResize}
              onPrice={(price, side) => {
                tapeFeed.setTicketPrice(price);
                tapeFeed.setTicketSideHint(side);
              }}
            />
          </main>

          <BottomDesk
            open={bottomPanelOpen()}
            height={layout().tradeDeskHeight}
            account={displayAccount()}
            positions={positions()}
            quotes={quotes()}
            orders={orders()}
            trades={trades()}
            selected={selected()}
            density={density()}
            ready={tradingReady()}
            ticketSymbol={selected()}
            ticketQuote={selectedQuote()}
            ticketAccount={account()}
            ticketAccountId={selectedAccount()}
            ticketPosition={positions()[selected()]}
            ticketDecimals={decimals()}
            ticketPrice={tapeFeed.ticketPrice()}
            ticketSideHint={tapeFeed.ticketSideHint()}
            onToggle={toggleBottomPanel}
            onResize={(event) => startResize("tradeDesk", event)}
            onSelect={selectSymbol}
            onCancel={cancelLiveOrder}
            onCancelAll={cancelAllOrders}
            onFlatten={flattenPositions}
            onReverse={reversePosition}
            onRoll={rollPosition}
            onPriceChange={tapeFeed.setTicketPrice}
            onSubmit={submitTicket}
            onPreflight={preflightTicket}
            onFeedback={notify}
          />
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
        <Match when={view() === "admin"}>
          <AdminPage />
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

      <AppFooter
        streamStatus={streamStatus()}
        ready={ready()}
        account={displayAccount()}
      />
    </div>
  );
}
