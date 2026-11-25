import { describe, expect, it } from "vitest";
import type { OrderSnapshot, TradeSnapshot } from "../../api/client";
import {
  defaultOrderSortDirection,
  defaultTradeSortDirection,
  sortOrderRows,
  sortTradeRows,
} from "./blotterSort";

function order(overrides: Partial<OrderSnapshot> & { order_id: string }): OrderSnapshot {
  return {
    instrument_id: "SHFE.rb2701",
    direction: "BUY",
    offset: "OPEN",
    status: "ALIVE",
    is_dead: false,
    limit_price: 3800,
    volume_orign: 1,
    volume_left: 1,
    insert_date_time: 1,
    ...overrides,
  };
}

function trade(overrides: Partial<TradeSnapshot> & { trade_id: string }): TradeSnapshot {
  return {
    instrument_id: "SHFE.rb2701",
    direction: "BUY",
    offset: "OPEN",
    price: 3800,
    volume: 1,
    trade_date_time: 1,
    ...overrides,
  };
}

describe("sortOrderRows", () => {
  const rows = [
    order({ order_id: "a", limit_price: 3800, insert_date_time: 3 }),
    order({ order_id: "b", limit_price: 3810, insert_date_time: 2 }),
    order({ order_id: "c", limit_price: null, insert_date_time: 1 }),
  ];

  it("sorts numeric columns and keeps null values at the bottom", () => {
    expect(
      sortOrderRows(rows, { id: "limit_price", direction: "desc" }).map((row) => row.order_id),
    ).toEqual(["b", "a", "c"]);
    expect(
      sortOrderRows(rows, { id: "limit_price", direction: "asc" }).map((row) => row.order_id),
    ).toEqual(["a", "b", "c"]);
    expect(rows.map((row) => row.order_id)).toEqual(["a", "b", "c"]);
  });

  it("uses descending for numeric columns and ascending for text", () => {
    expect(defaultOrderSortDirection("insert_date_time")).toBe("desc");
    expect(defaultOrderSortDirection("limit_price")).toBe("desc");
    expect(defaultOrderSortDirection("instrument_id")).toBe("asc");
  });

  it("sorts by the displayed status text", () => {
    const sorted = sortOrderRows(
      [
        order({ order_id: "z", status: "FINISHED", is_dead: true }),
        order({ order_id: "a", status: "ALIVE" }),
      ],
      { id: "status", direction: "asc" },
    );
    expect(sorted.map((row) => row.order_id)).toEqual(["a", "z"]);
  });
});

describe("sortTradeRows", () => {
  const rows = [
    trade({ trade_id: "a", price: 3800 }),
    trade({ trade_id: "b", price: 3790 }),
    trade({ trade_id: "c", price: 3810 }),
  ];

  it("sorts by price in either direction without mutating the input", () => {
    expect(
      sortTradeRows(rows, { id: "price", direction: "desc" }).map((row) => row.trade_id),
    ).toEqual(["c", "a", "b"]);
    expect(
      sortTradeRows(rows, { id: "price", direction: "asc" }).map((row) => row.trade_id),
    ).toEqual(["b", "a", "c"]);
    expect(rows.map((row) => row.trade_id)).toEqual(["a", "b", "c"]);
  });

  it("uses descending for numeric columns and ascending for text", () => {
    expect(defaultTradeSortDirection("trade_date_time")).toBe("desc");
    expect(defaultTradeSortDirection("price")).toBe("desc");
    expect(defaultTradeSortDirection("trade_id")).toBe("asc");
  });
});
