import { describe, expect, it } from "vitest";
import { feedbackPattern } from "./feedback";

describe("feedbackPattern", () => {
  it("uses a single quiet click cue", () => {
    const notes = feedbackPattern("click");
    expect(notes).toHaveLength(1);
    expect(notes[0].gain).toBeLessThan(0.05);
    expect(notes[0].duration).toBeLessThanOrEqual(0.05);
  });

  it("uses rising notes for success and falling notes for errors", () => {
    const success = feedbackPattern("success");
    expect(success.length).toBeGreaterThanOrEqual(2);
    expect(success[1].frequency).toBeGreaterThan(success[0].frequency);

    const error = feedbackPattern("error");
    expect(error.length).toBeGreaterThanOrEqual(2);
    expect(error[1].frequency).toBeLessThan(error[0].frequency);
  });
});
