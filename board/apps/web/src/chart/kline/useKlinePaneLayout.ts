import type { IChartApi } from "lightweight-charts";
import type { WasmSeries } from "../../indicators/wasm/types";
import { computePaneHeights } from "../indicatorLayout";
import type { PaneLegend } from "./KLineOverlay";

interface Options {
  getChart: () => IChartApi | undefined;
  getContainer: () => HTMLDivElement | undefined;
  getWasmSeries: () => WasmSeries[] | undefined;
  wasmPaneIndex: Map<string, number>;
  setPaneLegends: (legends: PaneLegend[]) => void;
}

/** Keeps indicator pane heights and absolutely-positioned legends in sync. */
export function useKlinePaneLayout(options: Options) {
  let paneResizeObserver: ResizeObserver | undefined;
  let paneLayoutSignature = "";
  let paneLayoutForce = false;
  let paneFrame = 0;
  let legendFrame = 0;

  function measuredTimeAxisHeight(): number {
    const container = options.getContainer();
    if (!container) return 30;
    const table = container.querySelector<HTMLTableElement>(".tv-lightweight-charts table");
    const lastRow = table?.rows.item(table.rows.length - 1);
    const measured = lastRow?.getBoundingClientRect().height ?? 0;
    return measured > 0 && measured < 100 ? measured : 30;
  }

  function refreshPaneLegends() {
    const chart = options.getChart();
    const container = options.getContainer();
    if (!chart || !container) return;
    const grouped = new Map<number, WasmSeries[]>();
    for (const item of options.getWasmSeries() ?? []) {
      if (item.pane === "main") continue;
      const pane = options.wasmPaneIndex.get(item.pane);
      if (pane === undefined) continue;
      const list = grouped.get(pane) ?? [];
      list.push(item);
      grouped.set(pane, list);
    }
    const hostTop = container.getBoundingClientRect().top;
    const next = [...grouped.entries()]
      .sort(([left], [right]) => left - right)
      .map(([pane, items]) => {
        const paneElement = chart.panes()[pane]?.getHTMLElement();
        const paneTop = paneElement
          ? Math.max(0, Math.round(paneElement.getBoundingClientRect().top - hostTop))
          : 0;
        return { pane, top: paneTop + 3, items };
      });
    options.setPaneLegends(next);
  }

  function scheduleLegendRefresh() {
    // Lightweight Charts applies pane height changes on its next layout pass;
    // defer the legend geometry read until that pass has completed.
    window.cancelAnimationFrame(legendFrame);
    legendFrame = window.requestAnimationFrame(() => {
      legendFrame = window.requestAnimationFrame(refreshPaneLegends);
    });
  }

  function scheduleImmediateLegendRefresh() {
    window.cancelAnimationFrame(legendFrame);
    legendFrame = window.requestAnimationFrame(refreshPaneLegends);
  }

  function observePaneGeometry() {
    const chart = options.getChart();
    if (!chart) return;
    if (!paneResizeObserver && typeof ResizeObserver !== "undefined") {
      paneResizeObserver = new ResizeObserver(() => scheduleImmediateLegendRefresh());
    }
    if (!paneResizeObserver) return;
    paneResizeObserver.disconnect();
    for (const pane of chart.panes()) {
      const element = pane.getHTMLElement();
      if (element) paneResizeObserver.observe(element);
    }
  }

  function updatePaneLayout(force: boolean) {
    const chart = options.getChart();
    const container = options.getContainer();
    if (!chart || !container) return;
    const panes = chart.panes();
    const signature = `${panes.length}:${container.clientWidth}x${container.clientHeight}`;
    if (!force && signature === paneLayoutSignature) {
      scheduleLegendRefresh();
      return;
    }
    paneLayoutSignature = signature;

    if (panes.length > 1) {
      const heights = computePaneHeights(
        container.clientHeight,
        panes.length,
        measuredTimeAxisHeight(),
      );
      if (heights) {
        if (Math.abs(panes[0].getHeight() - heights.main) > 1) {
          panes[0].setHeight(heights.main);
        }
        for (let index = 1; index < panes.length; index++) {
          if (Math.abs(panes[index].getHeight() - heights.sub) > 1) {
            panes[index].setHeight(heights.sub);
          }
        }
      }
    }
    observePaneGeometry();
    scheduleLegendRefresh();
  }

  function schedulePaneLayout(force = false) {
    if (force) paneLayoutForce = true;
    window.cancelAnimationFrame(paneFrame);
    paneFrame = window.requestAnimationFrame(() => {
      const runForced = paneLayoutForce;
      paneLayoutForce = false;
      updatePaneLayout(runForced);
    });
  }

  function dispose() {
    paneResizeObserver?.disconnect();
    paneResizeObserver = undefined;
    window.cancelAnimationFrame(paneFrame);
    window.cancelAnimationFrame(legendFrame);
  }

  return {
    schedulePaneLayout,
    scheduleImmediateLegendRefresh,
    updatePaneLayout,
    refreshPaneLegends,
    dispose,
  };
}
