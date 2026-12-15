import { describe, expect, it } from "vitest";
import type { AccountSnapshot, PositionSnapshot, Quote } from "../../api/client";
import {
  buildPositionRows,
  defaultPositionSortDirection,
  sortPositionRows,
  type PositionRow,
} from "./positionRows";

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

  it("derives per-unit open price from CTP total open cost", () => {
    const rows = buildPositionRows(
      {
        "CZCE.CF705": position({
          instrument_id: "CZCE.CF705",
          volume_long: 30,
          open_cost_long: 2_316_750,
          price_decs: 0,
        }),
      },
      {
        "CZCE.CF705": quote({
          instrument_id: "CZCE.CF705",
          volume_multiple: 0,
          last_price: 15250,
        }),
      },
      undefined,
    );
    expect(rows[0].openAverage).toBeCloseTo(15445);
    expect(rows[0].profit).toBeCloseTo((15250 - 15445) * 30 * 5);
    expect(rows[0].marketValue).toBeCloseTo(15250 * 30 * 5);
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

function row(overrides: Partial<PositionRow> & { symbol: string }): PositionRow {
  return {
    name: overrides.symbol,
    direction: "多",
    total: 0,
    openAverage: null,
    lastPrice: null,
    margin: 0,
    profit: 0,
    profitRatio: null,
    marketValue: null,
    capitalRatio: null,
    decimals: 2,
    ...overrides,
  };
}

describe("sortPositionRows", () => {
  const rows = [
    row({ symbol: "SHFE.rb2701", name: "螺纹钢", total: 2, profit: 100, lastPrice: 3800 }),
    row({ symbol: "DCE.m2705", name: "豆粕", total: 1, profit: -50, lastPrice: null }),
    row({ symbol: "CZCE.SA701", name: "纯碱", total: 5, profit: 20, lastPrice: 1500 }),
  ];

  it("sorts numeric columns descending and ascending", () => {
    expect(
      sortPositionRows(rows, { id: "total", direction: "desc" }).map((item) => item.symbol),
    ).toEqual(["CZCE.SA701", "SHFE.rb2701", "DCE.m2705"]);
    expect(
      sortPositionRows(rows, { id: "total", direction: "asc" }).map((item) => item.symbol),
    ).toEqual(["DCE.m2705", "SHFE.rb2701", "CZCE.SA701"]);
  });

  it("keeps null values at the bottom in both directions", () => {
    for (const direction of ["asc", "desc"] as const) {
      expect(
        sortPositionRows(rows, { id: "lastPrice", direction }).at(-1)?.symbol,
      ).toBe("DCE.m2705");
    }
  });

  it("uses text order for name and does not mutate the input", () => {
    expect(
      sortPositionRows(rows, { id: "name", direction: "asc" }).map((item) => item.name),
    ).toEqual(["纯碱", "豆粕", "螺纹钢"]);
    expect(rows.map((item) => item.symbol)).toEqual([
      "SHFE.rb2701",
      "DCE.m2705",
      "CZCE.SA701",
    ]);
  });

  it("uses descending for numeric first clicks and ascending for text", () => {
    expect(defaultPositionSortDirection("total")).toBe("desc");
    expect(defaultPositionSortDirection("profit")).toBe("desc");
    expect(defaultPositionSortDirection("name")).toBe("asc");
    expect(defaultPositionSortDirection("symbol")).toBe("asc");
  });
});
