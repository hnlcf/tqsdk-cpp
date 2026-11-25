import { createEffect, createMemo, createSignal, onCleanup, onMount, untrack } from "solid-js";
import {
  AreaSeries,
  CandlestickSeries,
  HistogramSeries,
  LineSeries,
  LineStyle,
  type CandlestickData,
  createChart,
  createSeriesMarkers,
  type IChartApi,
  type IPriceLine,
  type ISeriesMarkersPluginApi,
  type ISeriesApi,
  type LogicalRange,
  type SeriesType,
  type Time,
  type UTCTimestamp,
} from "lightweight-charts";
import type { OHLCV } from "../indicators/indicators";
import { chartColors, type Theme } from "./theme";
import type { WasmSeries } from "../indicators/wasm/types";
import type { ChartPositionLine } from "../lib/positionLines";
import { drawingLine, type ChartDrawing, type DrawMode, type NewChartDrawing } from "./drawings";
import { wasmSeriesLayoutKey } from "./indicatorLayout";
import { toCandlestick, toLineData, toLineStyle, toVolumeData } from "./seriesMapping";
import KLineOverlay, { type PaneLegend } from "./kline/KLineOverlay";
import {
  applyChartTheme,
  createCandleOptions,
  createChartOptions,
  createVolumeOptions,
} from "./kline/chartOptions";
import { histogramData } from "./kline/seriesData";
import { useKlinePaneLayout } from "./kline/useKlinePaneLayout";

interface Props {
  bars: OHLCV[];
  last?: OHLCV;
  symbol: string;
  /// 切换合约/周期时变化；只在该 key 变化时 fitContent。
  resetKey?: string;
  theme: Theme;
  priceDecimals?: number;
  wasmSeries?: WasmSeries[];
  positionLines?: ChartPositionLine[];
  drawings?: ChartDrawing[];
  drawMode?: DrawMode;
  onDrawing?: (drawing: NewChartDrawing) => void;
  onCrosshairTime?: (time: number | undefined) => void;
  syncTime?: number;
  /** 是否还有更早历史可拉取。 */
  hasOlderHistory?: boolean;
  loadingOlder?: boolean;
  onLoadOlder?: () => void;
}

type AnySeries = ISeriesApi<SeriesType>;

export default function KLineChart(props: Props) {
  let container: HTMLDivElement | undefined;
  let chart: IChartApi | undefined;
  let candle: ISeriesApi<"Candlestick"> | undefined;
  let volume: ISeriesApi<"Histogram"> | undefined;
  let priceLine: IPriceLine | undefined;
  const positionPriceLines = new Map<ChartPositionLine["side"], IPriceLine>();
  let dataKey = "";
  let appliedResetKey = "";
  let appliedWasmLayoutKey = "";
  let fitPending = true;
  let lastBarCount = 0;
  let lastFirstTime = 0;
  let olderWasLoading = false;
  let visibleRangeHandler: ((range: LogicalRange | null) => void) | undefined;
  const indicatorSeries = new Map<string, AnySeries>();
  const drawingSeries = new Map<string, AnySeries>();
  const wasmMarkers = new Map<string, ISeriesMarkersPluginApi<Time>>();
  const wasmPaneIndex = new Map<string, number>();
  let pendingTrend: { t1: number; price1: number } | undefined;
  let externalSync = false;
  let resizeObserver: ResizeObserver | undefined;
  const [ready, setReady] = createSignal(false);
  const [hover, setHover] = createSignal<OHLCV | undefined>();
  const [paneLegends, setPaneLegends] = createSignal<PaneLegend[]>([]);
  const paneLayout = useKlinePaneLayout({
    getChart: () => chart,
    getContainer: () => container,
    getWasmSeries: () => props.wasmSeries,
    wasmPaneIndex,
    setPaneLegends: (legends) => setPaneLegends(legends),
  });

  const colors = createMemo(() => chartColors(props.theme));
  const decimals = () => Math.max(0, Math.min(6, props.priceDecimals ?? 2));
  const legendBar = createMemo(() => hover() ?? props.last ?? props.bars.at(-1));
  const legendIndex = createMemo(() => {
    const time = legendBar()?.time;
    return time === undefined ? -1 : props.bars.findIndex((bar) => bar.time === time);
  });

  function ensurePane(index: number) {
    if (!chart) return;
    while (chart.panes().length <= index) chart.addPane();
  }

  function removeExtraPanes() {
    if (!chart) return;
    while (chart.panes().length > 1) {
      chart.removePane(chart.panes().length - 1);
    }
  }

  function clearIndicators() {
    if (!chart) return;
    for (const series of indicatorSeries.values()) {
      try {
        chart.removeSeries(series);
      } catch {
        // Chart may already be disposing; ignoring is safe.
      }
    }
    indicatorSeries.clear();
    wasmPaneIndex.clear();
    for (const markers of wasmMarkers.values()) markers.detach();
    wasmMarkers.clear();
    setPaneLegends([]);
    removeExtraPanes();
  }

  function addLine(
    key: string,
    options: Parameters<IChartApi["addSeries"]>[1],
    paneIndex = 0,
  ): AnySeries | undefined {
    if (!chart) return undefined;
    const series = chart.addSeries(LineSeries, options as never, paneIndex);
    indicatorSeries.set(key, series as AnySeries);
    return series as AnySeries;
  }

  function addWasmSeries() {
    if (!chart || !candle) return;
    const wasmPanes = new Map<string, number>();
    for (const item of props.wasmSeries ?? []) {
      let pane = 0;
      if (item.pane !== "main") {
        const existing = wasmPanes.get(item.pane);
        if (existing !== undefined) {
          pane = existing;
        } else {
          pane = Math.max(1, chart.panes().length);
          ensurePane(pane);
          wasmPanes.set(item.pane, pane);
          wasmPaneIndex.set(item.pane, pane);
        }
      }
      const key = `wasm-${item.id}`;
      const lineWidth = Math.min(4, Math.max(1, Math.round(item.lineWidth))) as 1 | 2 | 3 | 4;
      const common = {
        priceLineVisible: false,
        lastValueVisible: false,
        crosshairMarkerVisible: false,
      };
      if (item.plot === "markers") {
        wasmMarkers.set(key, createSeriesMarkers(candle, [], {}));
      } else if (item.plot === "band") {
        addLine(`${key}:upper`, {
          ...common,
          color: item.color,
          lineWidth,
          lineStyle: toLineStyle(item.lineStyle),
        }, pane);
        addLine(`${key}:lower`, {
          ...common,
          color: item.color,
          lineWidth,
          lineStyle: toLineStyle(item.lineStyle),
        }, pane);
      } else if (item.plot === "histogram") {
        indicatorSeries.set(
          key,
          chart.addSeries(HistogramSeries, { ...common, color: item.color }, pane) as AnySeries,
        );
      } else if (item.plot === "area") {
        indicatorSeries.set(
          key,
          chart.addSeries(
            AreaSeries,
            {
              ...common,
              lineColor: item.color,
              topColor: `${item.color}40`,
              bottomColor: `${item.color}00`,
              lineWidth,
            },
            pane,
          ) as AnySeries,
        );
      } else {
        addLine(key, {
          ...common,
          color: item.color,
          lineWidth,
          lineStyle: toLineStyle(item.lineStyle),
        }, pane);
      }
    }
  }

  function rebuildIndicators(force = false) {
    if (!chart || !candle) return;
    const layoutKey = wasmSeriesLayoutKey(props.wasmSeries);
    if (!force && layoutKey === appliedWasmLayoutKey) {
      updateWasmIndicators(props.bars);
      return;
    }
    appliedWasmLayoutKey = layoutKey;
    clearIndicators();
    addWasmSeries();
    updateWasmIndicators(props.bars);
    paneLayout.schedulePaneLayout(true);
  }

  function clearDrawings() {
    if (!chart) return;
    for (const series of drawingSeries.values()) {
      try {
        chart.removeSeries(series);
      } catch {
        // Chart may already be disposing.
      }
    }
    drawingSeries.clear();
  }

  function syncDrawings() {
    if (!chart) return;
    clearDrawings();
    for (const drawing of props.drawings ?? []) {
      const data = drawingLine(drawing, props.bars);
      if (data.length < 2) continue;
      const series = chart.addSeries(
        LineSeries,
        {
          color: "#f0b90b",
          lineWidth: 1,
          lineStyle: LineStyle.Dashed,
          priceLineVisible: false,
          lastValueVisible: false,
          crosshairMarkerVisible: false,
          title: drawing.kind === "horizontal" ? "水平线" : "趋势线",
        },
        0,
      );
      series.setData(data);
      drawingSeries.set(drawing.id, series as AnySeries);
    }
  }

  function updateWasmIndicators(bars: OHLCV[]) {
    for (const item of props.wasmSeries ?? []) {
      const key = `wasm-${item.id}`;
      if (item.plot === "band") {
        for (const [suffix, values] of [
          ["upper", item.values],
          ["lower", item.lower ?? new Float64Array()],
        ] as const) {
          const series = indicatorSeries.get(`${key}:${suffix}`);
          if (!series) continue;
          series.setData(toLineData(bars, values));
        }
        continue;
      }
      if (item.plot === "markers") {
        const markers = wasmMarkers.get(key);
        if (!markers) continue;
        markers.setMarkers(
          bars.flatMap((bar, index) => {
            const value = item.values[index];
            if (!Number.isFinite(value)) return [];
            return [{
              time: bar.time as UTCTimestamp,
              position: value >= 0 ? "aboveBar" as const : "belowBar" as const,
              color: item.color,
              shape: "circle" as const,
              text: item.title,
            }];
          }),
        );
        continue;
      }
      const series = indicatorSeries.get(key);
      if (!series) continue;
      if (item.plot === "histogram") {
        series.setData(histogramData(bars, item.values));
        continue;
      }
      series.setData(toLineData(bars, item.values));
    }
  }

  function syncPositionLines() {
    if (!candle) return;
    const desired = new Map<ChartPositionLine["side"], ChartPositionLine>();
    for (const line of props.positionLines ?? []) desired.set(line.side, line);

    for (const [side, line] of positionPriceLines) {
      if (desired.has(side)) continue;
      candle.removePriceLine(line);
      positionPriceLines.delete(side);
    }

    for (const [side, line] of desired) {
      const options = {
        price: line.price,
        color: side === "LONG" ? colors().up : colors().down,
        lineWidth: 1 as const,
        lineStyle: LineStyle.Dashed,
        axisLabelVisible: true,
        title: line.label,
      };
      const existing = positionPriceLines.get(side);
      if (existing) {
        existing.applyOptions(options);
      } else {
        positionPriceLines.set(side, candle.createPriceLine(options));
      }
    }
  }

  function updateSeriesData(forceFit: boolean) {
    if (!chart || !candle || !volume) return;
    const resetKey = `${props.symbol}|${props.resetKey ?? ""}`;
    if (resetKey !== appliedResetKey) {
      appliedResetKey = resetKey;
      dataKey = "";
      fitPending = true;
      lastBarCount = 0;
      lastFirstTime = 0;
      olderWasLoading = false;
      candle.setData([]);
      volume.setData([]);
      if (priceLine) {
        candle.removePriceLine(priceLine);
        priceLine = undefined;
      }
      updateWasmIndicators([]);
    }
    if (forceFit) fitPending = true;

    const bars = props.bars;
    if (bars.length === 0) {
      dataKey = "";
      lastBarCount = 0;
      lastFirstTime = 0;
      candle.setData([]);
      volume.setData([]);
      if (priceLine) {
        candle.removePriceLine(priceLine);
        priceLine = undefined;
      }
      updateWasmIndicators([]);
      return;
    }
    const nextKey = `${props.symbol}|${props.resetKey ?? ""}|${bars.length}|${bars[0].time}`;
    if (nextKey !== dataKey) {
      dataKey = nextKey;
      const visible = chart.timeScale().getVisibleLogicalRange();
      const added = bars.length - lastBarCount;
      const prepended =
        !fitPending && lastBarCount > 0 && added > 0 && bars[0].time < lastFirstTime;
      candle.setData(bars.map(toCandlestick));
      volume.setData(toVolumeData(bars, colors().volumeUp, colors().volumeDown));
      lastBarCount = bars.length;
      lastFirstTime = bars[0].time;
      if (fitPending) {
        chart.timeScale().fitContent();
        fitPending = false;
      } else if (prepended && visible) {
        // 历史页 prepend 会让所有逻辑下标右移 added；同步平移可视区，
        // 用户当前看的仍是同一段行情，不会跳回右端。
        chart.timeScale().setVisibleLogicalRange({
          from: visible.from + added,
          to: visible.to + added,
        });
      }
    } else {
      const last = props.last ?? bars[bars.length - 1];
      candle.update(toCandlestick(last));
      volume.update(toVolumeData([last], colors().volumeUp, colors().volumeDown)[0]);
    }
    updateWasmIndicators(bars);
    const last = props.last ?? bars[bars.length - 1];
    if (!priceLine) {
      priceLine = candle.createPriceLine({
        price: last.close,
        color: colors().ma[0],
        lineWidth: 1,
        lineStyle: 2,
        axisLabelVisible: true,
        title: "last",
      });
    } else {
      priceLine.applyOptions({ price: last.close });
    }
    syncPositionLines();
  }

  onMount(() => {
    if (!container) return;
    chart = createChart(container, createChartOptions(props.theme, decimals()));
    candle = chart.addSeries(CandlestickSeries, createCandleOptions(props.theme));
    volume = chart.addSeries(HistogramSeries, createVolumeOptions(props.theme));
    chart.priceScale("").applyOptions({ scaleMargins: { top: 0.8, bottom: 0 } });

    chart.subscribeClick((param) => {
      const activeChart = chart;
      if (!activeChart || props.drawMode === "none" || !param.point || !candle) return;
      const price = candle.coordinateToPrice(param.point.y);
      if (typeof price !== "number" || !Number.isFinite(price)) return;
      const rawTime =
        param.time ?? activeChart.timeScale().coordinateToTime(param.point.x) ?? undefined;
      if (props.drawMode === "horizontal") {
        props.onDrawing?.({ kind: "horizontal", price });
        return;
      }
      let time = typeof rawTime === "number" ? rawTime : Number(rawTime);
      if (!Number.isFinite(time)) {
        // Some Lightweight Charts versions return a business-day object here.
        // Fall back to the bar whose x coordinate is nearest the click.
        let bestDistance = Number.POSITIVE_INFINITY;
        let bestTime = props.bars.at(-1)?.time;
        for (const bar of props.bars) {
          const coordinate = activeChart.timeScale().timeToCoordinate(bar.time as Time);
          if (typeof coordinate !== "number") continue;
          const distance = Math.abs(coordinate - param.point.x);
          if (distance < bestDistance) {
            bestDistance = distance;
            bestTime = bar.time;
          }
        }
        time = Number(bestTime);
      }
      if (!Number.isFinite(time)) return;
      if (!pendingTrend) {
        pendingTrend = { t1: time, price1: price };
        return;
      }
      props.onDrawing?.({
        kind: "trend",
        t1: pendingTrend.t1,
        price1: pendingTrend.price1,
        t2: time,
        price2: price,
      });
      pendingTrend = undefined;
    });

    chart.subscribeCrosshairMove((param) => {
      if (externalSync) return;
      if (!param.point || !param.time || !candle) {
        setHover(undefined);
        props.onCrosshairTime?.(undefined);
        return;
      }
      const data = param.seriesData.get(candle) as CandlestickData<UTCTimestamp> | undefined;
      if (!data) {
        setHover(undefined);
        props.onCrosshairTime?.(undefined);
        return;
      }
      const time = Number(data.time);
      setHover({
        time,
        open: data.open,
        high: data.high,
        low: data.low,
        close: data.close,
        volume: props.bars.find((bar) => bar.time === time)?.volume ?? 0,
      });
      props.onCrosshairTime?.(time);
    });

    visibleRangeHandler = (range) => {
      if (!range || fitPending) return;
      if (!props.hasOlderHistory || props.loadingOlder) return;
      // from < 0 表示用户越过第一根 bar 继续向右拖动（向历史方向）；
      // fitContent 初始时 from≈0，不会误触发。
      if (range.from < -1) {
        props.onLoadOlder?.();
      }
    };
    chart.timeScale().subscribeVisibleLogicalRangeChange(visibleRangeHandler);

    setReady(true);
    updateSeriesData(true);
    rebuildIndicators(true);
    syncDrawings();

    if (typeof ResizeObserver !== "undefined") {
      resizeObserver = new ResizeObserver(() => paneLayout.schedulePaneLayout());
      resizeObserver.observe(container);
    }

    onCleanup(() => {
      resizeObserver?.disconnect();
      resizeObserver = undefined;
      paneLayout.dispose();
      if (chart && visibleRangeHandler) {
        chart.timeScale().unsubscribeVisibleLogicalRangeChange(visibleRangeHandler);
      }
      visibleRangeHandler = undefined;
      chart?.remove();
      chart = undefined;
      candle = undefined;
      volume = undefined;
      priceLine = undefined;
      positionPriceLines.clear();
      drawingSeries.clear();
    });
  });

  createEffect(() => {
    if (!ready() || !chart || !candle || !volume) return;
    applyChartTheme(chart, candle, volume, props.theme, decimals());
  });

  createEffect(() => {
    if (!ready() || !chart || !candle) return;
    // Live indicator values arrive in a new array every debounce. Only a
    // change in the series layout may remove/recreate panes; otherwise update
    // data in place so the pane separator stays fixed.
    const layoutKey = wasmSeriesLayoutKey(props.wasmSeries);
    if (layoutKey !== appliedWasmLayoutKey) {
      rebuildIndicators();
      return;
    }
    updateWasmIndicators(untrack(() => props.bars));
  });

  createEffect(() => {
    if (!ready() || !chart) return;
    props.drawings;
    props.bars.length;
    syncDrawings();
  });

  createEffect(() => {
    if (!ready() || !chart || !candle) return;
    const time = props.syncTime;
    if (time === undefined) {
      if (externalSync) {
        externalSync = false;
        chart.clearCrosshairPosition();
      }
      return;
    }
    const bar = props.bars.find((item) => item.time === time);
    if (!bar) return;
    externalSync = true;
    chart.setCrosshairPosition(bar.close, time as Time, candle);
    queueMicrotask(() => {
      externalSync = false;
    });
  });

  createEffect(() => {
    if (props.drawMode !== "trend") pendingTrend = undefined;
  });

  createEffect(() => {
    if (!ready()) return;
    props.symbol;
    props.resetKey;
    props.bars;
    props.last;
    // 实时更新不能 fitContent；只有 symbol/resetKey 切换或首次数据才重置缩放。
    updateSeriesData(false);
  });

  createEffect(() => {
    if (!ready() || !candle) return;
    syncPositionLines();
  });

  createEffect(() => {
    const hasMore = props.hasOlderHistory;
    const loading = props.loadingOlder;
    props.bars.length;
    if (loading) {
      olderWasLoading = true;
      return;
    }
    // 仅在用户真正触发过一次历史加载后，才允许“仍在最左端则续拉下一页”。
    // 这样可以避免初始 fitContent 的负 rightOffset 误触发自动请求。
    if (!olderWasLoading) return;
    olderWasLoading = false;
    if (!ready() || !chart || !hasMore) return;
    const frame = window.requestAnimationFrame(() => {
      if (!chart) return;
      const range = chart.timeScale().getVisibleLogicalRange();
      if (range && range.from < -1) {
        // 页面加载完成后如果用户仍在最左端，继续串行拉下一页；
        // loadOlder 内部有 loading/generation 双重去重。
        props.onLoadOlder?.();
      }
    });
    onCleanup(() => window.cancelAnimationFrame(frame));
  });

  return (
    <div class="chart-stage" data-bar-count={props.bars.length}>
      <KLineOverlay
        symbol={props.symbol}
        legendBar={legendBar()}
        legendIndex={legendIndex()}
        decimals={decimals()}
        wasmSeries={props.wasmSeries}
        paneLegends={paneLegends()}
        positionLines={props.positionLines}
        loadingOlder={props.loadingOlder}
      />
      <div ref={container} class="chart-canvas" aria-label={`${props.symbol} K线图`} />
    </div>
  );
}
