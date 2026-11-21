import { describe, expect, it } from "vitest";
import { applyRailResize, applyResize } from "./useWorkspaceLayout";
import { DEFAULT_WORKSPACE_LAYOUT } from "../lib/storage";

describe("applyResize", () => {
  it("moves the left/right rails and trade desk in the expected direction", () => {
    expect(applyResize("watchlist", 40, 0, DEFAULT_WORKSPACE_LAYOUT).watchlistWidth).toBe(276);
    expect(applyResize("rightRail", 40, 0, DEFAULT_WORKSPACE_LAYOUT).rightRailWidth).toBe(254);
    expect(applyResize("tradeDesk", 0, -40, DEFAULT_WORKSPACE_LAYOUT).tradeDeskHeight).toBe(470);
    expect(applyResize("tradeDesk", 0, 40, DEFAULT_WORKSPACE_LAYOUT).tradeDeskHeight).toBe(390);
  });

  it("clamps all panels to their usable bounds", () => {
    expect(applyResize("watchlist", -1000, 0, DEFAULT_WORKSPACE_LAYOUT).watchlistWidth).toBe(180);
    expect(applyResize("watchlist", 1000, 0, DEFAULT_WORKSPACE_LAYOUT).watchlistWidth).toBe(420);
    expect(applyResize("rightRail", -1000, 0, DEFAULT_WORKSPACE_LAYOUT).rightRailWidth).toBe(520);
    expect(applyResize("rightRail", 1000, 0, DEFAULT_WORKSPACE_LAYOUT).rightRailWidth).toBe(220);
    expect(applyResize("tradeDesk", 0, 1000, DEFAULT_WORKSPACE_LAYOUT).tradeDeskHeight).toBe(280);
    expect(applyResize("tradeDesk", 0, -1000, DEFAULT_WORKSPACE_LAYOUT).tradeDeskHeight).toBe(760);
  });
});

describe("applyRailResize", () => {
  it("moves height between two adjacent rail panels while preserving their sum", () => {
    const start = DEFAULT_WORKSPACE_LAYOUT;
    const pairBefore = start.rightRailWeights[0] + start.rightRailWeights[1];
    const next = applyRailResize(0, 100, 1000, start);
    expect(next.rightRailWeights[0]).toBeGreaterThan(start.rightRailWeights[0]);
    expect(next.rightRailWeights[1]).toBeLessThan(start.rightRailWeights[1]);
    expect(next.rightRailWeights[0] + next.rightRailWeights[1]).toBeCloseTo(pairBefore, 5);
    expect(next.rightRailWeights[2]).toBe(start.rightRailWeights[2]);
  });

  it("keeps the minimum weight instead of collapsing a panel", () => {
    const next = applyRailResize(1, -1000, 600, DEFAULT_WORKSPACE_LAYOUT);
    expect(next.rightRailWeights[1]).toBeCloseTo(0.3, 5);
    expect(next.rightRailWeights[2]).toBeGreaterThan(1.1);
  });

  it("ignores separators outside the three-panel rail", () => {
    expect(applyRailResize(2, 100, 600, DEFAULT_WORKSPACE_LAYOUT)).toEqual(
      DEFAULT_WORKSPACE_LAYOUT,
    );
  });
});
