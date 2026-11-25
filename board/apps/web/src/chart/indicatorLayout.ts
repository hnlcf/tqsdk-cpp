import type { WasmSeries } from "../indicators/wasm/types";

const MIN_SUB_PANE_HEIGHT = 84;
const MAX_SUB_PANE_HEIGHT = 128;
const MIN_MAIN_PANE_HEIGHT = 220;
const MIN_CRAMPED_SUB_PANE_HEIGHT = 48;

export interface PaneHeights {
  main: number;
  sub: number;
}

/**
 * Structural identity of the rendered WASM series. Values/lower arrays change
 * on every live bar, but they do not change which panes/series must exist.
 * Rebuilding on those arrays made the main/MACD separator jump every tick.
 */
export function wasmSeriesLayoutKey(series: WasmSeries[] | undefined): string {
  return (series ?? [])
    .map((item) =>
      [
        item.id,
        item.title,
        item.pane,
        item.plot,
        item.color,
        item.lineWidth,
        item.lineStyle ?? "",
      ].join("\u001f"),
    )
    .join("\u001e");
}

/**
 * Compute stable pane heights from the space the chart actually has above its
 * time axis. `paneHeights` are fed back through IPaneApi.setHeight; using
 * containerHeight - 24 previously ignored the 30px time axis and pressed for a
 * height the library could not apply, which kept re-triggering layout.
 */
export function computePaneHeights(
  containerHeight: number,
  paneCount: number,
  timeAxisHeight: number,
  separatorHeight = 1,
): PaneHeights | undefined {
  if (!Number.isFinite(containerHeight) || paneCount < 2) return undefined;
  const axis = Number.isFinite(timeAxisHeight) ? Math.max(0, timeAxisHeight) : 0;
  const separators = Math.max(0, paneCount - 1) * Math.max(0, separatorHeight);
  const available = Math.floor(containerHeight - axis - separators);
  if (available <= 0) return undefined;

  let sub = Math.min(
    MAX_SUB_PANE_HEIGHT,
    Math.max(MIN_SUB_PANE_HEIGHT, Math.round(available * 0.16)),
  );
  let main = available - sub * (paneCount - 1);
  if (main < MIN_MAIN_PANE_HEIGHT) {
    const subBudget = available - MIN_MAIN_PANE_HEIGHT;
    const cramped = Math.floor(subBudget / (paneCount - 1));
    if (cramped < MIN_CRAMPED_SUB_PANE_HEIGHT) return undefined;
    sub = cramped;
    main = available - sub * (paneCount - 1);
  }
  if (main <= 0 || sub <= 0) return undefined;
  return { main, sub };
}
