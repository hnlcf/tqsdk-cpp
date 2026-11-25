import { describe, expect, it } from "vitest";
import type { WasmSeries } from "../indicators/wasm/types";
import { computePaneHeights, wasmSeriesLayoutKey } from "./indicatorLayout";

function series(overrides: Partial<WasmSeries> = {}): WasmSeries {
  return {
    id: "macd:dif",
    title: "MACD DIF",
    pane: "macd",
    plot: "line",
    color: "#53b7ff",
    lineWidth: 1,
    values: new Float64Array([1, 2, 3]),
    ...overrides,
  };
}

describe("wasmSeriesLayoutKey", () => {
  it("does not change when only live values change", () => {
    const before = wasmSeriesLayoutKey([series()]);
    const after = wasmSeriesLayoutKey([
      series({ values: new Float64Array([4, 5, 6]), lower: new Float64Array([0, 0, 0]) }),
    ]);
    expect(after).toBe(before);
  });

  it("changes when pane, plot, style or series set changes", () => {
    const base = wasmSeriesLayoutKey([series()]);
    expect(wasmSeriesLayoutKey([series({ pane: "main" })])).not.toBe(base);
    expect(wasmSeriesLayoutKey([series({ plot: "histogram" })])).not.toBe(base);
    expect(wasmSeriesLayoutKey([series({ color: "#ff0000" })])).not.toBe(base);
    expect(wasmSeriesLayoutKey([series({ lineWidth: 2 })])).not.toBe(base);
    expect(wasmSeriesLayoutKey([series({ lineStyle: "dashed" })])).not.toBe(base);
    expect(wasmSeriesLayoutKey([series(), series({ id: "macd:dea" })])).not.toBe(base);
  });
});

describe("computePaneHeights", () => {
  it("reserves the time axis and pane separator for a MACD subpane", () => {
    expect(computePaneHeights(460, 2, 30)).toEqual({ main: 345, sub: 84 });
  });

  it("uses 16% for the subpane within the documented 84-128px range", () => {
    expect(computePaneHeights(760, 2, 30)).toEqual({ main: 612, sub: 117 });
  });

  it("shrinks subpanes instead of overflowing the main pane on short charts", () => {
    const heights = computePaneHeights(400, 3, 30);
    expect(heights).toBeDefined();
    const { main, sub } = heights!;
    expect(main).toBe(220);
    expect(sub).toBe(74);
    expect(main + sub * 2 + 2 + 30).toBe(400);
  });

  it("returns undefined when the chart is too short to split safely", () => {
    expect(computePaneHeights(250, 2, 30)).toBeUndefined();
    expect(computePaneHeights(460, 1, 30)).toBeUndefined();
  });
});
