import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cancelAlgoTask, configureApi, createAlgoTask, listAlgoTasks } from "./client";

const order = {
  instrument_id: "SHFE.rb2701",
  direction: "BUY" as const,
  offset: "OPEN" as const,
  price_type: "LIMIT" as const,
  limit_price: 3800,
  time_cond: "GFD" as const,
  volume_cond: "ANY" as const,
  volume: 5,
};

describe("algorithm task API", () => {
  beforeEach(() => configureApi("/api"));
  afterEach(() => vi.unstubAllGlobals());

  it("creates a task with the account scope and payload", async () => {
    let called = "";
    let init: RequestInit | undefined;
    vi.stubGlobal("fetch", async (input: string | URL | Request, requestInit?: RequestInit) => {
      called = String(input);
      init = requestInit;
      return new Response(
        JSON.stringify({ success: true, task_id: "algo-1", algo: "TWAP" }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      );
    });
    await createAlgoTask(
      {
        order,
        algo: "TWAP",
        price_mode: "PASSIVE",
        display_volume: 2,
        levels: 2,
        duration_sec: 60,
        interval_sec: 5,
        price_offset_ticks: 1,
      },
      "acct-a",
    );
    expect(called).toContain("/api/algo?account=acct-a");
    expect(init?.method).toBe("POST");
    const payload = JSON.parse(String(init?.body));
    expect(payload.algo).toBe("TWAP");
    expect(payload.order.instrument_id).toBe("SHFE.rb2701");
    expect(payload.duration_sec).toBe(60);
  });

  it("lists tasks for the current account", async () => {
    let called = "";
    vi.stubGlobal("fetch", async (input: string | URL | Request) => {
      called = String(input);
      return new Response(JSON.stringify({ account: "acct-a", algos: [] }), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      });
    });
    const result = await listAlgoTasks("acct-a");
    expect(called).toContain("/api/algos?account=acct-a");
    expect(result.algos).toEqual([]);
  });

  it("cancels a task by id", async () => {
    let called = "";
    let method = "";
    vi.stubGlobal("fetch", async (input: string | URL | Request, init?: RequestInit) => {
      called = String(input);
      method = init?.method ?? "GET";
      return new Response(JSON.stringify({ success: true, task_id: "algo 1" }), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      });
    });
    await cancelAlgoTask("algo 1", "acct-a");
    expect(called).toContain("/api/algo/algo%201?account=acct-a");
    expect(method).toBe("DELETE");
  });
});
