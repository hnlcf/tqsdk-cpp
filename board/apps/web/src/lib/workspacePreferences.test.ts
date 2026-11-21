import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DEFAULT_WORKSPACE_LAYOUT,
  readChartGrid,
  readDensity,
  readFocusMode,
  readGridSymbols,
  readOptionFocus,
  readWorkspaceLayout,
  saveChartGrid,
  saveDensity,
  saveFocusMode,
  saveGridSymbols,
  saveOptionFocus,
  saveWorkspaceLayout,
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

  it("remembers focused option contracts per underlying", () => {
    expect(readOptionFocus("SHFE.rb2701")).toBeUndefined();
    saveOptionFocus("SHFE.rb2701", "SHFE.rb2701C3800");
    saveOptionFocus("DCE.m2701", "DCE.m2701C3000");
    expect(readOptionFocus("SHFE.rb2701")).toBe("SHFE.rb2701C3800");
    expect(readOptionFocus("DCE.m2701")).toBe("DCE.m2701C3000");
  });

  it("persists the trade desk height and right-rail weights", () => {
    const layout = {
      ...DEFAULT_WORKSPACE_LAYOUT,
      tradeDeskHeight: 512,
      rightRailWeights: [1.45, 0.65, 1.1] as [number, number, number],
    };
    saveWorkspaceLayout(layout);
    expect(readWorkspaceLayout()).toEqual(layout);
  });

  it("migrates legacy table height and repairs malformed rail weights", () => {
    window.localStorage.setItem(
      "tqsdk.workspace.layout.v1",
      JSON.stringify({
        watchlistWidth: 250,
        rightRailWidth: 300,
        tableHeight: 360,
        rightRailWeights: [9],
      }),
    );
    const migrated = readWorkspaceLayout();
    expect(migrated.watchlistWidth).toBe(250);
    expect(migrated.rightRailWidth).toBe(300);
    expect(migrated.tradeDeskHeight).toBe(360);
    expect(migrated.rightRailWeights).toEqual(DEFAULT_WORKSPACE_LAYOUT.rightRailWeights);

    window.localStorage.setItem(
      "tqsdk.workspace.layout.v1",
      JSON.stringify({ tableHeight: 180 }),
    );
    expect(readWorkspaceLayout().tradeDeskHeight).toBe(430);
  });
});
