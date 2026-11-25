import { describe, expect, it } from "vitest";
import type { PositionSnapshot } from "../api/client";
import { buildPositionLines } from "./positionLines";

const position = (overrides: Partial<PositionSnapshot> = {}): PositionSnapshot => ({
  instrument_id: "SHFE.rb2701",
  volume_long: 2,
  volume_short: 0,
  open_price_long: 3750,
  open_price_short: null,
  position_price_long: 3700,
  position_price_short: null,
  volume_multiple: 10,
  ...overrides,
});

describe("buildPositionLines", () => {
  it("builds a long line with current floating profit", () => {
    const lines = buildPositionLines({ position: position(), markPrice: 3800, decimals: 0 });
    expect(lines).toHaveLength(1);
    expect(lines[0]).toMatchObject({
      id: "long",
      side: "LONG",
      price: 3750,
      volume: 2,
      pnl: 1000,
    });
    expect(lines[0].label).toContain("多 2手 @3,750");
    expect(lines[0].label).toContain("+1,000.00");
  });

  it("builds a short line with inverse profit direction", () => {
    const lines = buildPositionLines({
      position: position({
        volume_long: 0,
        volume_short: 1,
        open_price_long: null,
        open_price_short: 3800,
      }),
      markPrice: 3790,
      decimals: 0,
    });
    expect(lines).toHaveLength(1);
    expect(lines[0].side).toBe("SHORT");
    expect(lines[0].pnl).toBe(100);
    expect(lines[0].label).toContain("空 1手");
    expect(lines[0].label).toContain("+100.00");
  });

  it("returns both legs when the account is hedged", () => {
    const lines = buildPositionLines({
      position: position({
        volume_long: 2,
        volume_short: 1,
        open_price_long: 3750,
        open_price_short: 3800,
      }),
      markPrice: 3790,
      decimals: 0,
    });
    expect(lines.map((line) => line.side)).toEqual(["LONG", "SHORT"]);
    expect(lines[0].pnl).toBe(800);
    expect(lines[1].pnl).toBe(100);
  });

  it("falls back to position_price_* and the quote volume multiple", () => {
    const lines = buildPositionLines({
      position: position({
        open_price_long: null,
        position_price_long: 3700,
        volume_multiple: null,
      }),
      markPrice: 3750,
      volumeMultiple: 10,
      decimals: 0,
    });
    expect(lines[0].price).toBe(3700);
    expect(lines[0].pnl).toBe(1000);
  });

  it("omits legs without volume or a valid cost basis", () => {
    expect(buildPositionLines({ position: position({ volume_long: 0 }) })).toEqual([]);
    expect(
      buildPositionLines({
        position: position({ open_price_long: null, position_price_long: null }),
      }),
    ).toEqual([]);
  });

  it("keeps the line but shows an unknown PnL when no mark is available", () => {
    const lines = buildPositionLines({ position: position(), decimals: 0 });
    expect(lines).toHaveLength(1);
    expect(lines[0].pnl).toBeUndefined();
    expect(lines[0].label).toContain("浮盈 —");
  });
});
