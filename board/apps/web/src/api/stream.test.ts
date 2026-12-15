import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createMarketStream } from "./client";

class FakeSocket {
  static readonly OPEN = 1;
  static readonly CLOSED = 3;
  static instances: FakeSocket[] = [];

  readyState = 0;
  sent: string[] = [];
  onmessage: ((event: { data: string }) => void) | null = null;
  onclose: (() => void) | null = null;
  onerror: (() => void) | null = null;

  constructor(readonly url: string) {
    FakeSocket.instances.push(this);
  }

  open() {
    this.readyState = FakeSocket.OPEN;
  }

  send(data: string) {
    this.sent.push(data);
  }

  message(value: unknown) {
    this.onmessage?.({ data: JSON.stringify(value) });
  }

  close() {
    this.readyState = FakeSocket.CLOSED;
    this.onclose?.();
  }

  fail() {
    this.onerror?.();
  }
}

describe("market stream", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    FakeSocket.instances = [];
    vi.stubGlobal("WebSocket", FakeSocket);
    vi.stubGlobal("window", {
      setTimeout,
      clearTimeout,
      setInterval,
      clearInterval,
      location: { protocol: "http:", host: "127.0.0.1:5175" },
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("keeps account scope in the WebSocket URL", () => {
    const stream = createMarketStream({}, "B");
    expect(FakeSocket.instances).toHaveLength(1);
    expect(FakeSocket.instances[0].url).toContain("/api/stream?account=B");
    stream.close();
  });

  it("reconnects with backoff and re-subscribes after welcome", () => {
    const statuses: string[] = [];
    const stream = createMarketStream(
      {
        onStatus: (status) => statuses.push(status),
      },
      "A",
    );
    const first = FakeSocket.instances[0];
    first.open();
    first.message({ type: "welcome", protocol: 1 });
    expect(statuses).toContain("online");
    expect(first.sent[0]).toContain('"op":"subscribe"');

    first.close();
    expect(statuses.at(-1)).toBe("offline");
    vi.advanceTimersByTime(300);
    expect(FakeSocket.instances).toHaveLength(2);
    expect(FakeSocket.instances[1].url).toContain("account=A");

    const second = FakeSocket.instances[1];
    second.open();
    second.message({ type: "welcome", protocol: 1 });
    expect(second.sent[0]).toContain('"op":"subscribe"');
    stream.close();
  });

  it("coalesces quote frames into one render batch", () => {
    const batches: Array<Record<string, unknown>> = [];
    const stream = createMarketStream({
      onQuote: (quotes) => batches.push(quotes),
    });
    const socket = FakeSocket.instances[0];
    socket.open();
    socket.message({ type: "welcome", protocol: 1 });
    socket.message({ type: "snapshot", data: { quotes: { "SHFE.rb2701": { last_price: 100 } } } });
    socket.message({ type: "diff", data: { quotes: { "SHFE.rb2701": { last_price: 101 } } } });
    socket.message({ type: "diff", data: { quotes: { "SHFE.rb2701": { volume: 120 } } } });
    expect(batches).toHaveLength(0);
    vi.advanceTimersByTime(1);
    expect(batches).toHaveLength(1);
    const quote = batches[0]["SHFE.rb2701"] as { last_price: number; volume: number };
    expect(quote.last_price).toBe(101);
    expect(quote.volume).toBe(120);
    stream.close();
  });

  it("applies kline payloads from both snapshot and diff frames", () => {
    const klines: Array<[string, string, unknown]> = [];
    const stream = createMarketStream({
      onKline: (symbol, duration, payload) => klines.push([symbol, duration, payload]),
    });
    const socket = FakeSocket.instances[0];
    socket.open();
    socket.message({ type: "welcome", protocol: 1 });
    const snapshotPayload = { bars: [{ datetime: 1, open: 10, high: 11, low: 9, close: 10 }] };
    socket.message({
      type: "snapshot",
      data: { klines: { "SHFE.rb2701": { "60000000000": snapshotPayload } } },
    });
    const diffPayload = { bars: [{ datetime: 60, open: 10, high: 12, low: 10, close: 12 }] };
    socket.message({
      type: "diff",
      data: { klines: { "SHFE.rb2701": { "60000000000": diffPayload } } },
    });
    expect(klines).toEqual([
      ["SHFE.rb2701", "60000000000", snapshotPayload],
      ["SHFE.rb2701", "60000000000", diffPayload],
    ]);
    stream.close();
  });

  it("releases removed symbols and klines with the unsubscribe op", () => {
    const stream = createMarketStream({}, "A");
    const socket = FakeSocket.instances[0];
    socket.open();
    socket.message({ type: "welcome", protocol: 1 });
    stream.setSubscription(
      ["SHFE.rb2701", "SHFE.rb2701C3800"],
      [{ symbol: "SHFE.rb2701", duration_ns: 60_000_000_000 }],
      ["account", "orders"],
    );
    stream.setSubscription(["SHFE.rb2701"], [], ["account", "orders"]);
    const messages = socket.sent.map((item) => JSON.parse(item) as Record<string, unknown>);
    const unsubscribe = messages.find((message) => message.op === "unsubscribe");
    expect(unsubscribe).toBeTruthy();
    expect(unsubscribe?.symbols).toEqual(["SHFE.rb2701C3800"]);
    expect(unsubscribe?.klines).toEqual([
      { symbol: "SHFE.rb2701", duration_ns: 60_000_000_000 },
    ]);
    expect(messages.some((message) => message.release === true)).toBe(false);
    stream.close();
  });

  it("closing one account stream does not reconnect it", () => {
    const a = createMarketStream({}, "A");
    const b = createMarketStream({}, "B");
    a.close();
    vi.advanceTimersByTime(10_000);
    expect(FakeSocket.instances).toHaveLength(2);
    b.close();
  });
});
