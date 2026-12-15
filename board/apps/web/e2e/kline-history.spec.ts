import { expect, test, type Page } from "@playwright/test";

const SYMBOL = "KQ.m@SHFE.rb";
const DURATION_NS = 60_000_000_000;
const INITIAL_BARS = 200;
const OLDER_BARS = 300;
const BASE_NS = 1_790_000_000_000_000_000;

function makeBar(index: number) {
  const close = 3_000 + ((index % 40) - 20);
  return {
    datetime: BASE_NS + index * DURATION_NS,
    open: close - 1,
    high: close + 2,
    low: close - 2,
    close,
    volume: 100 + index,
    open_oi: 1_000 + index,
    close_oi: 1_001 + index,
  };
}

const initialBars = Array.from({ length: INITIAL_BARS }, (_, index) => makeBar(index));

async function installStableWebSocket(page: Page) {
  await page.addInitScript(() => {
    class StableSocket {
      static readonly OPEN = 1;
      static readonly CLOSED = 3;
      readyState = 0;
      binaryType = "arraybuffer";
      onopen: (() => void) | null = null;
      onmessage: ((event: { data: string | ArrayBuffer }) => void) | null = null;
      onclose: (() => void) | null = null;
      onerror: (() => void) | null = null;
      constructor() {
        window.setTimeout(() => {
          this.readyState = StableSocket.OPEN;
          this.onopen?.();
          this.onmessage?.({ data: JSON.stringify({ type: "welcome" }) });
        }, 10);
      }
      send() {}
      close() {
        this.readyState = StableSocket.CLOSED;
        this.onclose?.();
      }
    }
    Object.defineProperty(window, "WebSocket", { value: StableSocket, configurable: true });
    localStorage.setItem("tqsdk.selected.v1", "KQ.m@SHFE.rb");
    localStorage.setItem("tqsdk.workspace.density.v1", "compact");
  });
}

async function mockHistoryApi(page: Page) {
  const historyRequests: URL[] = [];
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (!url.pathname.startsWith("/api/")) {
      await route.continue();
      return;
    }
    const path = url.pathname.replace(/^\/api/, "");
    let body: unknown = {};
    if (path === "/readyz") {
      body = { ready: true, md: { connected: true, ready: true }, td: { connected: true } };
    } else if (path === "/accounts") {
      body = { default: "default", accounts: [{ account_id: "default", ready: true }] };
    } else if (path === "/trading-snapshot") {
      body = {
        account: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 0 },
        positions: {},
        orders: {},
        trades: {},
      };
    } else if (path === "/portfolio") {
      body = {
        accounts: {},
        positions: [],
        totals: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 0 },
      };
    } else if (path === "/quotes") {
      body = {
        quotes: {
          [SYMBOL]: {
            instrument_id: SYMBOL,
            last_price: 3000,
            price_tick: 1,
            volume_multiple: 10,
            instrument_name: "螺纹钢主连",
          },
        },
      };
    } else if (path.startsWith("/quote/")) {
      body = {
        instrument_id: SYMBOL,
        last_price: 3000,
        bid_price1: 2999,
        ask_price1: 3001,
        price_tick: 1,
        volume_multiple: 10,
        instrument_name: "螺纹钢主连",
      };
    } else if (path.startsWith("/kline/")) {
      const before = Number(url.searchParams.get("before") ?? 0);
      const limit = Number(url.searchParams.get("limit") ?? INITIAL_BARS);
      if (!before) {
        body = {
          symbol: SYMBOL,
          duration_ns: DURATION_NS,
          bars: initialBars,
          has_more: true,
          next_before: initialBars[0].datetime,
          source: "stream",
        };
      } else {
        historyRequests.push(url);
        // 让 loading 指示器有可见窗口，同时验证并发去重。
        await new Promise((resolve) => setTimeout(resolve, 900));
        const older = Array.from({ length: OLDER_BARS }, (_, index) =>
          makeBar(-OLDER_BARS + index),
        ).filter((bar) => bar.datetime < before);
        body = {
          symbol: SYMBOL,
          duration_ns: DURATION_NS,
          bars: older.slice(-limit),
          has_more: false,
          next_before: older[0]?.datetime,
          source: "tq",
        };
      }
    } else if (path.startsWith("/catalog/instruments")) {
      body = {
        instruments: [
          {
            instrument_id: SYMBOL,
            name: "螺纹钢主连",
            exchange_id: "SHFE",
            last_price: 3000,
          },
        ],
        count: 1,
        catalog: { loaded: true },
      };
    }
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify(body),
    });
  });
  return historyRequests;
}

test("dragging a K-line chart left loads and prepends older backend pages", async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1200 });
  await installStableWebSocket(page);
  const historyRequests = await mockHistoryApi(page);
  await page.goto("/?theme=dark");
  const stage = page.locator(".chart-stage").first();
  await expect(stage).toHaveAttribute("data-bar-count", String(INITIAL_BARS), {
    timeout: 20_000,
  });

  await expect(page.locator(".chart-canvas canvas").first()).toBeVisible({ timeout: 10_000 });
  const box = await page.locator(".chart-canvas").first().boundingBox();
  if (!box) throw new Error("chart canvas missing");
  // Slow/headless CI runners may still be painting the first chart frame when
  // data-bar-count updates; retry the pan gesture until the history request
  // starts instead of assuming the chart is immediately interactive.
  for (let attempt = 0; attempt < 20 && historyRequests.length === 0; attempt++) {
    await page.mouse.move(box.x + box.width * 0.25, box.y + box.height * 0.45);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width * 0.72, box.y + box.height * 0.45, { steps: 14 });
    await page.mouse.up();
    await page.waitForTimeout(220);
  }

  await expect(page.locator(".chart-history-loading")).toBeVisible({ timeout: 3_000 });
  await expect
    .poll(() => historyRequests.length, { timeout: 10_000 })
    .toBeGreaterThanOrEqual(1);
  expect(historyRequests[0].searchParams.get("before")).toBe(String(initialBars[0].datetime));
  expect(historyRequests[0].searchParams.get("limit")).toBe(String(OLDER_BARS));
  await expect
    .poll(async () => Number(await stage.getAttribute("data-bar-count")), { timeout: 8_000 })
    .toBe(INITIAL_BARS + OLDER_BARS);
});
