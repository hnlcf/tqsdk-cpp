import { describe, expect, it } from "vitest";
import type { PositionSnapshot, Quote } from "../api/client";
import { displayAccount, liveFloatProfit } from "./accountValuation";

function position(overrides: Partial<PositionSnapshot> & { instrument_id: string }): PositionSnapshot {
  return { volume_long: 0, volume_short: 0, ...overrides };
}

function quote(instrument_id: string, last_price: number): Quote {
  return { instrument_id, last_price };
}

describe("liveFloatProfit", () => {
  it("marks long and short legs with the latest quote", () => {
    const positions = {
      "SHFE.rb2701": position({
        instrument_id: "SHFE.rb2701",
        volume_long: 2,
        open_price_long: 3700,
        volume_multiple: 10,
      }),
      "DCE.m2705": position({
        instrument_id: "DCE.m2705",
        volume_short: 1,
        open_price_short: 3050,
        volume_multiple: 10,
      }),
    };
    expect(
      liveFloatProfit(positions, {
        "SHFE.rb2701": quote("SHFE.rb2701", 3800),
        "DCE.m2705": quote("DCE.m2705", 3000),
      }),
    ).toBe(2500);
  });

  it("falls back to the server P&L when a quote is unavailable", () => {
    const positions = {
      "SHFE.rb2701": position({
        instrument_id: "SHFE.rb2701",
        volume_long: 1,
        float_profit: 123,
      }),
    };
    expect(liveFloatProfit(positions, {})).toBe(123);
  });
});

describe("displayAccount", () => {
  it("replaces stale float P&L and equity only when positions exist", () => {
    const account = { balance: 1_000_000, available: 900_000, float_profit: 100 };
    const positions = {
      "SHFE.rb2701": position({
        instrument_id: "SHFE.rb2701",
        volume_long: 1,
        open_price_long: 3700,
        volume_multiple: 10,
      }),
    };
    expect(
      displayAccount(account, positions, { "SHFE.rb2701": quote("SHFE.rb2701", 3800) }),
    ).toEqual({ balance: 1_000_900, available: 900_000, float_profit: 1000 });
    expect(displayAccount(account, {}, {})).toBe(account);
    expect(displayAccount(undefined, positions, {})).toBeUndefined();
  });
});
