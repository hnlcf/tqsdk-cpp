import { describe, expect, it } from "vitest";
import { tradeDateTime } from "./labels";

const MILLISECONDS = Date.UTC(2026, 10, 16, 2, 30, 0, 123);
const NANOSECONDS = Number(BigInt(MILLISECONDS) * 1_000_000n);

describe("tradeDateTime", () => {
  it("formats exchange-local full datetime with milliseconds", () => {
    expect(tradeDateTime(NANOSECONDS)).toBe("2026-11-16 10:30:00.123");
  });

  it("accepts microsecond, millisecond and second timestamps", () => {
    expect(tradeDateTime(MILLISECONDS * 1_000)).toBe("2026-11-16 10:30:00.123");
    expect(tradeDateTime(MILLISECONDS)).toBe("2026-11-16 10:30:00.123");
    expect(tradeDateTime(Math.floor(MILLISECONDS / 1_000))).toBe(
      "2026-11-16 10:30:00.000",
    );
  });

  it("accepts numeric strings and exchange-local datetime strings", () => {
    expect(tradeDateTime(String(NANOSECONDS))).toBe("2026-11-16 10:30:00.123");
    expect(tradeDateTime("2026-11-16 10:30:00.123")).toBe("2026-11-16 10:30:00.123");
    expect(tradeDateTime("20261116 10:30:00")).toBe("2026-11-16 10:30:00.000");
  });

  it("renders missing and invalid timestamps as an em dash", () => {
    expect(tradeDateTime()).toBe("—");
    expect(tradeDateTime(0)).toBe("—");
    expect(tradeDateTime(Number.NaN)).toBe("—");
    expect(tradeDateTime("not-a-time")).toBe("—");
  });
});
