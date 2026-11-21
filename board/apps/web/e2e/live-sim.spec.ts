import { expect, test, type Page } from "@playwright/test";

test.use({ video: "on", videoSize: { width: 1280, height: 720 } });

const baseQuote = (symbol: string, price: number) => ({
  instrument_id: symbol,
  datetime: "2026-11-16 10:30:00.000000",
  last_price: price,
  bid_price1: price - 1,
  ask_price1: price + 1,
  bid_volume1: 10,
  ask_volume1: 12,
  pre_close: price - 6,
  pre_settlement: price - 6,
  volume: 12000,
  open_interest: 68000,
  price_tick: 1,
  volume_multiple: 10,
  instrument_name: "螺纹钢",
});

const bars = Array.from({ length: 40 }, (_, index) => ({
  datetime: 1_760_000_000_000_000_000 + index * 60_000_000_000,
  open: 3780 + index * 0.3,
  high: 3790 + index * 0.3,
  low: 3770 + index * 0.3,
  close: 3785 + index * 0.3,
  volume: 100 + index,
}));

async function mockRest(page: Page) {
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    if (!url.pathname.startsWith("/api/")) {
      await route.continue();
      return;
    }
    const path = url.pathname.replace(/^\/api/, "");
    let body: unknown = {};
    if (path === "/readyz") {
      body = { ready: true, md: { connected: true, ready: true }, td: { connected: true, phase: "open" } };
    } else if (path === "/accounts") {
      body = { default: "default", accounts: [{ account_id: "default", ready: true }] };
    } else if (path.startsWith("/trading-snapshot")) {
      body = {
        account: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 2400 },
        positions: {
          "SHFE.rb2701": {
            instrument_id: "SHFE.rb2701",
            volume_long: 2,
            volume_short: 0,
            open_price_long: 3750,
            last_price: 3800,
            margin: 76000,
            float_profit: 1000,
            volume_multiple: 10,
          },
        },
        orders: Object.fromEntries(
          Array.from({ length: 500 }, (_, index) => [
            `perf-${index}`,
            {
              order_id: `perf-${index}`,
              instrument_id: "SHFE.rb2701",
              direction: index % 2 ? "SELL" : "BUY",
              offset: "OPEN",
              status: "ALIVE",
              is_dead: false,
              volume_orign: 1,
              volume_left: 1,
              limit_price: 3800,
            },
          ]),
        ),
        trades: {},
      };
    } else if (path === "/portfolio") {
      body = {
        accounts: {},
        positions: [{ account_id: "default", instrument_id: "SHFE.rb2701", volume_long: 2, volume_short: 0 }],
        totals: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 2400 },
      };
    } else if (path.startsWith("/quote/")) {
      body = baseQuote(path.slice("/quote/".length), 3800);
    } else if (path === "/quotes") {
      body = { quotes: { "SHFE.rb2701": baseQuote("SHFE.rb2701", 3800) } };
    } else if (path.startsWith("/kline/")) {
      body = { symbol: "SHFE.rb2701", duration_ns: 60_000_000_000, bars };
    } else if (path.startsWith("/catalog/instruments")) {
      body = { instruments: [{ instrument_id: "SHFE.rb2701", name: "螺纹钢", exchange_id: "SHFE" }], count: 1, catalog: { loaded: true } };
    } else if (path === "/pre-insert") {
      body = { ok: true, margin: 380, commission: 2, available: 900000, max_volume: 100 };
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
}

async function installLiveSocket(page: Page) {
  await page.addInitScript(() => {
    class LiveSocket {
      static readonly OPEN = 1;
      static readonly CLOSED = 3;
      readyState = 0;
      binaryType = "arraybuffer";
      onopen: (() => void) | null = null;
      onmessage: ((event: { data: string | ArrayBuffer }) => void) | null = null;
      onclose: (() => void) | null = null;
      onerror: (() => void) | null = null;
      private timer: number | undefined;
      private tick = 0;
      private symbols = ["SHFE.rb2701"];

      constructor(readonly url: string) {
        window.setTimeout(() => {
          this.readyState = LiveSocket.OPEN;
          this.onopen?.();
          this.onmessage?.({ data: JSON.stringify({ type: "welcome" }) });
          this.timer = window.setInterval(() => this.pushDiff(), 90);
        }, 20);
      }

      private quote(symbol: string, price: number) {
        return {
          instrument_id: symbol,
          datetime: "2026-11-16 10:30:00.000000",
          last_price: price,
          bid_price1: price - 1,
          ask_price1: price + 1,
          bid_volume1: 10,
          ask_volume1: 12,
          pre_close: price - 6,
          pre_settlement: price - 6,
          volume: 12000 + this.tick,
          open_interest: 68000,
          price_tick: 1,
          volume_multiple: 10,
          instrument_name: "螺纹钢",
        };
      }

      private pushDiff() {
        if (this.readyState !== LiveSocket.OPEN) return;
        const price = 3800 + Math.sin(this.tick / 3) * 8;
        const payload = {
          type: "diff",
          data: {
            quotes: Object.fromEntries(this.symbols.map((symbol) => [symbol, this.quote(symbol, price)])),
            klines: {
              "SHFE.rb2701": {
                "60000000000": {
                  bars: [{ datetime: 1_760_000_000_000_000_000 + (40 + this.tick) * 60_000_000_000, open: price - 1, high: price + 2, low: price - 2, close: price, volume: 200 + this.tick }],
                },
              },
            },
          },
        };
        this.tick++;
        this.onmessage?.({ data: JSON.stringify(payload) });
      }

      send(data: string) {
        try {
          const message = JSON.parse(data) as { op?: string; symbols?: string[] };
          if (message.op === "subscribe" && message.symbols?.length) {
            this.symbols = [...new Set([...this.symbols, ...message.symbols])];
            const quotes = Object.fromEntries(this.symbols.map((symbol) => [symbol, this.quote(symbol, 3800)]));
            this.onmessage?.({ data: JSON.stringify({ type: "snapshot", data: { quotes } }) });
          }
        } catch {
          // Ignore malformed test frames.
        }
      }

      close() {
        this.readyState = LiveSocket.CLOSED;
        if (this.timer !== undefined) window.clearInterval(this.timer);
        this.onclose?.();
      }
    }
    Object.defineProperty(window, "WebSocket", { value: LiveSocket, configurable: true });
  });
}

test("live market simulation: streaming quotes and real user interactions", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  await installLiveSocket(page);
  await mockRest(page);
  await page.goto("/?theme=dark");
  await expect(page.locator(".symbol-title h1")).toHaveText("SHFE.rb2701");
  await expect(page.locator(".positions-table")).toContainText("SHFE.rb2701");

  const firstPrice = await page.locator(".quote-block strong").textContent();
  await expect
    .poll(() => page.locator(".quote-block strong").textContent(), { timeout: 3000 })
    .not.toBe(firstPrice);

  await page.locator(".table-tabs button", { hasText: "委托" }).click();
  expect(await page.locator(".table-scroll tbody tr").count()).toBeLessThan(100);
  await page.locator(".table-tabs button", { hasText: "持仓" }).click();

  if ((await page.evaluate(() => document.documentElement.dataset.density)) !== "compact") {
    await page.locator(".layout-menu-trigger").click();
    await page.getByLabel("切换密度").click();
  }
  expect(await page.evaluate(() => document.documentElement.dataset.density)).toBe("compact");
  await page.locator(".layout-menu-trigger").click();
  await page.getByLabel("切换专注图表").click();
  await expect(page.locator(".watchlist")).toBeHidden();
  await expect(page.locator(".trading-area")).toBeHidden();
  await page.locator(".layout-menu-trigger").click();
  await page.getByLabel("切换专注图表").click();
  await expect(page.locator(".watchlist")).toBeVisible();
  await page.locator(".layout-menu-trigger").click();
  await page.getByLabel("切换密度").click();
  expect(await page.evaluate(() => document.documentElement.dataset.density)).toBe("standard");

  for (const [label, count] of [
    ["2×2", 4],
    ["2×4", 8],
    ["1×1", 1],
  ] as const) {
    await page.locator(".layout-menu-trigger").click();
    await page.locator(".layout-segment").getByRole("button", { name: label, exact: true }).click();
    if (count === 1) {
      await expect(page.locator(".center-column")).toBeVisible();
    } else {
      await expect(page.locator(".grid-cell")).toHaveCount(count);
    }
  }

  await page.keyboard.press("Alt+g");
  await expect(page.locator(".grid-cell")).toHaveCount(4);
  await page.keyboard.press("Alt+g");
  await expect(page.locator(".grid-cell")).toHaveCount(8);
  await page.locator(".layout-menu-trigger").click();
  await page.locator(".layout-segment").getByRole("button", { name: "1×1", exact: true }).click();
  await page.keyboard.press("Alt+f");
  await expect(page.locator(".watchlist")).toBeHidden();
  await page.keyboard.press("Alt+f");
  await expect(page.locator(".watchlist")).toBeVisible();

  const askRow = page.locator(".depth-row.ask").last();
  await askRow.click();
  expect(Number(await page.getByLabel("下单价格").inputValue())).toBeGreaterThan(0);
  await expect(page.locator(".ticket-side-hint")).toContainText("买入");

  await page.getByRole("button", { name: "5m", exact: true }).click();
  await expect(page.getByRole("button", { name: "5m", exact: true })).toHaveClass(/active/);
  await page.getByRole("button", { name: "分时", exact: true }).click();
  await expect(page.getByRole("button", { name: "分时", exact: true })).toHaveClass(/active/);
  await page.getByRole("button", { name: "1m", exact: true }).click();

  await page.getByRole("button", { name: "保证金预检" }).click();
  await expect(page.locator(".ticket-message")).toContainText("预检通过");

  const reverseButton = page.getByRole("button", { name: "反手" });
  await expect(reverseButton).toBeEnabled();
  await page.waitForTimeout(100);
  await reverseButton.click();
  await expect(page.getByRole("dialog", { name: "反手 SHFE.rb2701" })).toBeVisible();
  await page.getByRole("button", { name: "取消" }).click();
  await expect(page.getByRole("dialog", { name: "反手 SHFE.rb2701" })).toHaveCount(0);

  for (const viewport of [
    { width: 1440, height: 900 },
    { width: 1024, height: 768 },
    { width: 1280, height: 720 },
  ]) {
    await page.setViewportSize(viewport);
    const overflow = await page.evaluate(
      () => document.documentElement.scrollWidth - window.innerWidth,
    );
    expect(overflow).toBeLessThanOrEqual(1);
  }

  await page.getByRole("button", { name: "浅色" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
  await page.getByRole("button", { name: "深色" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");

  await page.waitForTimeout(700);
  expect(errors).toEqual([]);
});
