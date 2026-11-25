import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DEFAULT_ORDER_SORT,
  DEFAULT_POSITION_COLUMNS,
  DEFAULT_POSITION_SORT,
  DEFAULT_TRADE_SORT,
  readOrderSort,
  readPositionColumns,
  readPositionSort,
  readTradeSort,
  resetPositionColumns,
  saveOrderSort,
  savePositionColumns,
  savePositionSort,
  saveTradeSort,
} from "./tablePreferences";

describe("position column preferences", () => {
  beforeEach(() => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", {
      localStorage: {
        getItem: (key: string) => values.get(key) ?? null,
        setItem: (key: string, value: string) => values.set(key, value),
        clear: () => values.clear(),
      },
    });
  });

  afterEach(() => vi.unstubAllGlobals());

  it("uses stable default columns", () => {
    expect(readPositionColumns()).toEqual(DEFAULT_POSITION_COLUMNS);
    expect(resetPositionColumns()[0].id).toBe("symbol");
  });

  it("keeps order, visibility and width after persistence", () => {
    const columns = readPositionColumns();
    const next = [
      { ...columns[1], visible: false },
      { ...columns[0], width: 180 },
      ...columns.slice(2),
    ];
    savePositionColumns(next);
    const restored = readPositionColumns();
    expect(restored[0].id).toBe("name");
    expect(restored[0].visible).toBe(false);
    expect(restored.find((column) => column.id === "symbol")?.width).toBe(180);
  });

  it("always keeps symbol visible and repairs malformed widths", () => {
    savePositionColumns([
      { id: "symbol", visible: false, width: 1 },
      { id: "name", visible: true, width: 9_999 },
    ]);
    const restored = readPositionColumns();
    expect(restored.find((column) => column.id === "symbol")?.visible).toBe(true);
    expect(restored.find((column) => column.id === "symbol")?.width).toBe(48);
    expect(restored.find((column) => column.id === "name")?.width).toBe(320);
    expect(restored).toHaveLength(DEFAULT_POSITION_COLUMNS.length);
  });
});

describe("table sort preferences", () => {
  beforeEach(() => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", {
      localStorage: {
        getItem: (key: string) => values.get(key) ?? null,
        setItem: (key: string, value: string) => values.set(key, value),
        clear: () => values.clear(),
      },
    });
  });

  afterEach(() => vi.unstubAllGlobals());

  it("uses stable defaults for positions, orders and trades", () => {
    expect(readPositionSort()).toEqual(DEFAULT_POSITION_SORT);
    expect(readOrderSort()).toEqual(DEFAULT_ORDER_SORT);
    expect(readTradeSort()).toEqual(DEFAULT_TRADE_SORT);
  });

  it("persists each table sort independently", () => {
    savePositionSort({ id: "profit", direction: "desc" });
    saveOrderSort({ id: "limit_price", direction: "asc" });
    saveTradeSort({ id: "trade_id", direction: "desc" });
    expect(readPositionSort()).toEqual({ id: "profit", direction: "desc" });
    expect(readOrderSort()).toEqual({ id: "limit_price", direction: "asc" });
    expect(readTradeSort()).toEqual({ id: "trade_id", direction: "desc" });
  });

  it("falls back when persisted columns or directions are invalid", () => {
    window.localStorage.setItem(
      "tqsdk.table.positions.sort.v1",
      JSON.stringify({ id: "not-a-column", direction: "sideways" }),
    );
    window.localStorage.setItem(
      "tqsdk.table.orders.sort.v1",
      JSON.stringify({ id: "limit_price", direction: "sideways" }),
    );
    expect(readPositionSort()).toEqual(DEFAULT_POSITION_SORT);
    expect(readOrderSort()).toEqual({ id: "limit_price", direction: "desc" });
    expect(readTradeSort()).toEqual(DEFAULT_TRADE_SORT);
  });
});
