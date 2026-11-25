import { describe, expect, it } from "vitest";
import type { AccountSnapshot, PositionSnapshot, Quote } from "../../api/client";
import { buildPositionRows } from "./positionRows";

function position(overrides: Partial<PositionSnapshot>): PositionSnapshot {
  return {
    instrument_id: "DCE.m2705",
    instrument_name: "豆粕2705",
    volume_long: 0,
    volume_short: 0,
    ...overrides,
  } as PositionSnapshot;
}

function quote(overrides: Partial<Quote>): Quote {
  return {
    instrument_id: "DCE.m2705",
    volume_multiple: 10,
    last_price: 3800,
    ...overrides,
  } as Quote;
}

describe("buildPositionRows", () => {
  it("merges long/short volume and recomputes P&L from live quote", () => {
    const rows = buildPositionRows(
      {
        "DCE.m2705": position({
          volume_long: 1,
          volume_short: 2,
          open_price_long: 3700,
          open_price_short: 3750,
          price_decs: 0,
          margin: 12000,
        }),
      },
      { "DCE.m2705": quote({ last_price: 3800 }) },
      { balance: 240000 } as AccountSnapshot,
    );

    expect(rows).toHaveLength(1);
    const row = rows[0];
    expect(row.direction).toBe("双向");
    expect(row.total).toBe(3);
    expect(row.openAverage).toBeCloseTo((3700 * 1 + 3750 * 2) / 3);
    expect(row.lastPrice).toBe(3800);
    expect(row.profit).toBeCloseTo((3800 - 3700) * 1 * 10 + (3750 - 3800) * 2 * 10);
    expect(row.profitRatio).toBeCloseTo(row.profit / 12000);
    expect(row.marketValue).toBe(3 * 3800 * 10);
    expect(row.capitalRatio).toBeCloseTo(12000 / 240000);
  });

  it("falls back to position last price and stored P&L without a quote", () => {
    const rows = buildPositionRows(
      {
        "DCE.m2705": position({
          volume_long: 2,
          open_price_long: 3750,
          last_price: 3770,
          float_profit_long: 400,
          volume_multiple: 10,
          price_decs: 0,
        }),
      },
      {},
      undefined,
    );

    expect(rows[0].lastPrice).toBe(3770);
    expect(rows[0].profit).toBe(400);
    expect(rows[0].marketValue).toBe(2 * 3770 * 10);
    expect(rows[0].capitalRatio).toBeNull();
  });

  it("drops flat contracts", () => {
    const rows = buildPositionRows(
      { "DCE.m2705": position({ volume_long: 0, volume_short: 0 }) },
      {},
      undefined,
    );
    expect(rows).toEqual([]);
  });
});
