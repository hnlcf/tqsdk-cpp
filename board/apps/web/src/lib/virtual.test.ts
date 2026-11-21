import { describe, expect, it } from "vitest";
import { virtualWindow } from "./virtual";

describe("virtualWindow", () => {
  it("returns everything for short tables", () => {
    expect(virtualWindow(5, 0, 200, 30)).toEqual({
      start: 0,
      end: 5,
      paddingTop: 0,
      paddingBottom: 0,
    });
  });

  it("renders only the visible window plus overscan", () => {
    const result = virtualWindow(1000, 900, 180, 30, 2);
    expect(result.start).toBe(28);
    expect(result.end).toBe(38);
    expect(result.paddingTop).toBe(28 * 30);
    expect(result.paddingBottom).toBe((1000 - 38) * 30);
  });

  it("clamps invalid and edge inputs", () => {
    expect(virtualWindow(0, 10, 100, 30)).toEqual({
      start: 0,
      end: 0,
      paddingTop: 0,
      paddingBottom: 0,
    });
    expect(virtualWindow(10, 99999, 100, 30, 6).end).toBe(10);
  });
});
