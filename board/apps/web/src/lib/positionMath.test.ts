import { describe, expect, it } from "vitest";
import type { PositionSnapshot, Quote } from "../api/types";
import { positionMultiplier, positionOpenPrice } from "./positionMath";

const position = (overrides: Partial<PositionSnapshot> = {}): PositionSnapshot => ({
  instrument_id: "CZCE.CF705",
  ...overrides,
});

describe("positionMath", () => {
  it("prefers the position multiplier over quote and product fallback", () => {
    const row = position({ volume_multiple: 7 });
    const quote = { volume_multiple: 9 } as Quote;
    expect(positionMultiplier(row, quote)).toBe(7);
  });

  it("uses quote metadata then built-in product fallback", () => {
    const row = position();
    expect(positionMultiplier(row, { volume_multiple: 9 } as Quote)).toBe(9);
    expect(positionMultiplier(row, { volume_multiple: 0 } as Quote)).toBe(5);
  });

  it("derives open price from total cost and falls back to explicit price", () => {
    expect(positionOpenPrice(30, 2_316_750, null, 5)).toBe(15445);
    expect(positionOpenPrice(30, null, 15400, 5)).toBe(15400);
    expect(positionOpenPrice(0, 100, null, 5)).toBeNull();
  });
});
