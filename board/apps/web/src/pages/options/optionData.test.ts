import { describe, expect, it } from "vitest";
import type {
  OptionAnalytics,
  OptionChain,
  OptionChainItem,
  OptionAnalyticsRow,
  OptionSurface,
  OptionSurfaceRow,
  Quote,
} from "../../api/client";
import type { PayoffLeg } from "../../components/PayoffChart";
import {
  averageLegIv,
  buildChainRows,
  buildPayoffLegs,
  buildSurfaceRows,
  daysToExpiry,
  findAtmStrike,
  initialOptionFocus,
  mergeOptionBars,
  quoteSeedForChain,
  spotPriceOf,
} from "./optionData";

function quote(instrument_id: string, last_price: number): Quote {
  return { instrument_id, last_price };
}

function item(
  instrument_id: string,
  strike_price: number,
  option_class: "CALL" | "PUT",
  last_price = 100,
): OptionChainItem {
  return {
    instrument_id,
    class: "OPTION",
    exchange_id: "SHFE",
    name: instrument_id,
    product: "rb",
    product_name: "螺纹钢",
    underlying_symbol: "SHFE.rb2701",
    option_class,
    strike_price,
    last_price,
    pre_volume: 0,
    open_interest: 0,
    volume_multiple: 10,
    price_tick: 1,
    expire_datetime: 1_800_000_000,
    expired: false,
    quote: quote(instrument_id, last_price),
  };
}

function chain(): OptionChain {
  return {
    underlying: "SHFE.rb2701",
    underlying_contract: {
      ...item("SHFE.rb2701", 0, "CALL"),
      class: "FUTURE",
      option_class: "",
      last_price: 3800,
    },
    underlying_quote: quote("SHFE.rb2701", 3800),
    expire_datetime: 1_800_000_000,
    product: "rb",
    product_name: "螺纹钢",
    calls: [item("rb2701C3900", 3900, "CALL"), item("rb2701C3800", 3800, "CALL")],
    puts: [item("rb2701P3800", 3800, "PUT"), item("rb2701P3700", 3700, "PUT")],
  };
}

function surfaceRow(index: number): OptionSurfaceRow {
  return {
    instrument_id: `opt-${index}`,
    right: index % 2 ? "PUT" : "CALL",
    strike: 3000 + index,
    time_to_expiry: 0.1,
    market_price: 10,
    implied_volatility: 0.2,
    price: 10,
    intrinsic: 0,
    time_value: 10,
    greeks: { delta: 0.5, gamma: 0.01, vega: 1, theta: -1, rho: 0 },
  };
}

function leg(id: string, iv: number): PayoffLeg {
  return {
    id,
    instrumentId: id,
    optionClass: "CALL",
    strike: 3800,
    premium: 100,
    multiplier: 10,
    iv,
  };
}

describe("optionData", () => {
  it("merges calls and puts into sorted strike rows", () => {
    const rows = buildChainRows(chain());
    expect(rows.map((row) => row.strike)).toEqual([3700, 3800, 3900]);
    expect(rows[1].call?.instrument_id).toBe("rb2701C3800");
    expect(rows[1].put?.instrument_id).toBe("rb2701P3800");
    expect(rows[0].call).toBeUndefined();
  });

  it("finds the ATM strike from analytics or the underlying mark", () => {
    const fixture = chain();
    expect(findAtmStrike(fixture, undefined)).toBe(3800);
    const analytics = { atm_strike: 3900 } as OptionAnalytics;
    expect(findAtmStrike(fixture, analytics)).toBe(3900);
  });

  it("restores remembered focus, otherwise picks the call nearest spot", () => {
    const fixture = chain();
    expect(initialOptionFocus(fixture, "rb2701C3900")?.instrument_id).toBe("rb2701C3900");
    expect(initialOptionFocus(fixture)?.instrument_id).toBe("rb2701C3800");
  });

  it("builds payoff legs and quote seeds from the chain snapshot", () => {
    const fixture = chain();
    const analytics = new Map<string, OptionAnalyticsRow>([
      [
        "rb2701C3800",
        {
          instrument_id: "rb2701C3800",
          right: "CALL",
          strike: 3800,
          time_to_expiry: 0.1,
          market_price: 100,
          implied_volatility: 0.35,
          price: 100,
          intrinsic: 0,
          time_value: 100,
          greeks: { delta: 0.5, gamma: 0.01, vega: 1, theta: -1, rho: 0 },
        },
      ],
    ]);
    const legs = buildPayoffLegs({
      selected: [fixture.calls[1]],
      analyticsBySymbol: analytics,
      quoteOf: (selected) => selected?.quote,
      fallbackIv: 0.2,
    });
    expect(legs[0].premium).toBe(100);
    expect(legs[0].iv).toBe(0.35);
    const seed = quoteSeedForChain("SHFE.rb2701", fixture);
    expect(Object.keys(seed)).toHaveLength(5);
    expect(seed["rb2701P3700"].last_price).toBe(100);
    expect(
      spotPriceOf(
        { ...fixture.underlying_quote, last_price: "-" as unknown as number, pre_settlement: 3025 },
        fixture.underlying_contract,
      ),
    ).toBe(3025);
    expect(
      spotPriceOf(
        { ...fixture.underlying_quote, last_price: 3100 },
        fixture.underlying_contract,
      ),
    ).toBe(3100);
  });

  it("computes average IV, expiry days and full surface rows", () => {
    expect(averageLegIv([leg("a", 0.2), leg("b", 0.4)], 0.3)).toBeCloseTo(0.3);
    expect(averageLegIv([], 0.25)).toBe(0.25);
    const fixture = chain();
    const now = fixture.expire_datetime * 1000 - 10 * 86_400_000;
    expect(daysToExpiry(fixture, now)).toBeCloseTo(10);
    const surface: OptionSurface = {
      underlying: "SHFE.rb2701",
      spot: 3800,
      rate: 0.02,
      dividend: 0,
      model: "european",
      steps: 120,
      expiries: [
        {
          expire_datetime: fixture.expire_datetime,
          time_to_expiry: 0.1,
          atm_strike: 3800,
          rows: Array.from({ length: 401 }, (_, index) => surfaceRow(index)),
        },
      ],
    };
    const rows = buildSurfaceRows(surface);
    expect(rows).toHaveLength(401);
    expect(rows[0].expire).toBe(fixture.expire_datetime);
    expect(rows[0].atmStrike).toBe(3800);
  });

  it("merges incremental live option bars and honors reset updates", () => {
    const bar = (time: number, close: number) => ({
      time,
      open: close,
      high: close + 1,
      low: close - 1,
      close,
      volume: 10,
    });
    const initial = [bar(60, 10), bar(120, 11)];
    const updated = mergeOptionBars(initial, [bar(120, 12), bar(180, 13)]);
    expect(updated.map((item) => [item.time, item.close])).toEqual([
      [60, 10],
      [120, 12],
      [180, 13],
    ]);
    const reset = mergeOptionBars(updated, [bar(240, 14)], true);
    expect(reset.map((item) => item.time)).toEqual([240]);
  });
});
