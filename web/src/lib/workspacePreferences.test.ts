import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  readChartGrid,
  readDensity,
  readFocusMode,
  readGridSymbols,
  saveChartGrid,
  saveDensity,
  saveFocusMode,
  saveGridSymbols,
} from "./storage";

describe("dense workspace preferences", () => {
  beforeEach(() => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", {
      localStorage: {
        getItem: (key: string) => values.get(key) ?? null,
        setItem: (key: string, value: string) => values.set(key, value),
        clear: () => values.clear(),
      },
      location: { search: "" },
    });
  });

  afterEach(() => vi.unstubAllGlobals());

  it("defaults to the professional compact density and chart grid", () => {
    expect(readDensity()).toBe("compact");
    expect(readChartGrid()).toBe("1x1");
    expect(readFocusMode()).toBe(false);
  });

  it("round-trips density, focus and grid choices", () => {
    saveDensity("standard");
    saveFocusMode(true);
    saveChartGrid("2x4");
    expect(readDensity()).toBe("standard");
    expect(readFocusMode()).toBe(true);
    expect(readChartGrid()).toBe("2x4");
  });

  it("deduplicates and bounds grid symbols", () => {
    saveGridSymbols([
      "SHFE.rb2701",
      "SHFE.rb2701",
      "DCE.m2701",
      "",
      "CZCE.SA701",
    ]);
    expect(readGridSymbols()).toEqual(["SHFE.rb2701", "DCE.m2701", "CZCE.SA701"]);
  });
});
