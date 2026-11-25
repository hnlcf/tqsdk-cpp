import { describe, expect, it } from "vitest";
import type { Quote } from "../api/client";
import { mergeQuote, mergeQuoteMap } from "./quotes";

const fullQuote = (): Quote => ({
  instrument_id: "SHFE.rb2701",
  datetime: "2026-11-25 10:00:00.000000",
  instrument_name: "螺纹钢",
  price_decs: 1,
  last_price: 3800,
  open: 3790,
  highest: 3810,
  lowest: 3780,
  pre_settlement: 3770,
  bid_price1: 3799,
  ask_price1: 3801,
  bid_volume1: 12,
  ask_volume1: 8,
  volume: 12000,
  open_interest: 68000,
});

describe("mergeQuote", () => {
  it("keeps fields that a WS field-diff does not repeat", () => {
    const previous = fullQuote();
    const merged = mergeQuote(previous, {
      instrument_id: previous.instrument_id,
      datetime: "2026-11-25 10:00:01.000000",
      last_price: 3802,
      volume: 12001,
    });

    expect(merged.last_price).toBe(3802);
    expect(merged.volume).toBe(12001);
    expect(merged.open).toBe(3790);
    expect(merged.highest).toBe(3810);
    expect(merged.lowest).toBe(3780);
    expect(merged.pre_settlement).toBe(3770);
    expect(merged.bid_price1).toBe(3799);
    expect(merged.bid_volume1).toBe(12);
    expect(merged.instrument_name).toBe("螺纹钢");
    expect(previous.last_price).toBe(3800);
  });

  it("does not let an explicit null erase the last known value", () => {
    const merged = mergeQuote(fullQuote(), {
      instrument_id: "SHFE.rb2701",
      last_price: null,
      bid_price1: null,
    });

    expect(merged.last_price).toBe(3800);
    expect(merged.bid_price1).toBe(3799);
  });

  it("accepts a null when there was no previous value", () => {
    const merged = mergeQuote(
      { instrument_id: "SHFE.rb2701" },
      { instrument_id: "SHFE.rb2701", last_price: null },
    );
    expect(merged.last_price).toBeNull();
  });

  it("keeps the symbol identity when a diff omits instrument_id", () => {
    const merged = mergeQuote(fullQuote(), {
      last_price: 3803,
    } as Quote);
    expect(merged.instrument_id).toBe("SHFE.rb2701");
  });
});

describe("mergeQuoteMap", () => {
  it("merges each symbol independently and leaves unrelated symbols intact", () => {
    const previous = {
      "SHFE.rb2701": fullQuote(),
      "DCE.m2701": { ...fullQuote(), instrument_id: "DCE.m2701", last_price: 3000 },
    };
    const merged = mergeQuoteMap(previous, {
      "SHFE.rb2701": { last_price: 3805 } as Quote,
      "DCE.m2701": { last_price: 3002, volume: 9000 } as Quote,
    });

    expect(merged["SHFE.rb2701"].last_price).toBe(3805);
    expect(merged["SHFE.rb2701"].open).toBe(3790);
    expect(merged["DCE.m2701"].last_price).toBe(3002);
    expect(merged["DCE.m2701"].volume).toBe(9000);
    expect(merged["DCE.m2701"].pre_settlement).toBe(3770);
    expect(previous["SHFE.rb2701"].last_price).toBe(3800);
  });
});
