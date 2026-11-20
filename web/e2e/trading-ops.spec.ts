import { expect, test, type Page } from "@playwright/test";

const quote = (symbol = "SHFE.rb2701", price = 3800) => ({
  instrument_id: symbol,
  datetime: "2026-11-16 10:30:00.000000",
  last_price: price,
  bid_price1: price - 1,
  ask_price1: price + 1,
  bid_volume1: 10,
  ask_volume1: 12,
  pre_close: price - 4,
  pre_settlement: price - 4,
  volume: 12345,
  open_interest: 67890,
  price_tick: 1,
  volume_multiple: 10,
  instrument_name: "螺纹钢",
});

const bars = Array.from({ length: 12 }, (_, index) => ({
  datetime: 1_760_000_000_000_000_000 + index * 60_000_000_000,
  open: 3780 + index,
  high: 3790 + index,
  low: 3770 + index,
  close: 3785 + index,
  volume: 100 + index,
}));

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
  });
}

async function mockApi(page: Page, surfaceRows: boolean) {
  const requests: Array<{ method: string; path: string; search: string; body: string }> = [];
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (!url.pathname.startsWith("/api/")) {
      await route.continue();
      return;
    }
    const path = url.pathname.replace(/^\/api/, "");
    requests.push({ method: request.method(), path, search: url.search, body: request.postData() ?? "" });
    let body: unknown = {};
    if (path === "/readyz") {
      body = { ready: true, md: { connected: true, ready: true }, td: { connected: true, phase: "open" } };
    } else if (path === "/accounts") {
      body = { default: "default", accounts: [{ account_id: "default", ready: true }] };
    } else if (path.startsWith("/trading-snapshot")) {
      body = {
        account: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 0 },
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
        orders: {
          r1: {
            order_id: "r1",
            instrument_id: "SHFE.rb2701",
            direction: "BUY",
            offset: "OPEN",
            status: "ALIVE",
            is_dead: false,
            volume_orign: 2,
            volume_left: 2,
            limit_price: 3750,
          },
        },
        trades: {},
      };
    } else if (path === "/portfolio") {
      body = {
        accounts: {},
        positions: [{ account_id: "default", instrument_id: "SHFE.rb2701", volume_long: 2, volume_short: 0 }],
        totals: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 1000 },
      };
    } else if (path.startsWith("/quote/")) {
      body = quote(path.slice("/quote/".length));
    } else if (path === "/quotes") {
      body = { quotes: { "SHFE.rb2701": quote() } };
    } else if (path.startsWith("/kline/")) {
      body = { symbol: path.split("/")[2], duration_ns: 60_000_000_000, bars };
    } else if (path.startsWith("/catalog/instruments")) {
      body = {
        instruments: [{ instrument_id: "SHFE.rb2701", name: "螺纹钢", exchange_id: "SHFE", last_price: 3800 }],
        count: 1,
        catalog: { loaded: true },
      };
    } else if (path.startsWith("/catalog/options/products")) {
      body = {
        products: [{ exchange: "SHFE", product: "rb", product_name: "螺纹钢期权", underlying_symbol: "SHFE.rb2701" }],
        catalog: { loaded: true },
      };
    } else if (path.startsWith("/catalog/option-chain/")) {
      body = {
        underlying: "SHFE.rb2701",
        underlying_contract: { instrument_id: "SHFE.rb2701", name: "螺纹钢", last_price: 3800 },
        underlying_quote: quote(),
        calls: [{
          instrument_id: "SHFE.rb2701C3800",
          name: "螺纹钢认购",
          strike_price: 3800,
          option_class: "CALL",
          volume_multiple: 10,
          quote: quote("SHFE.rb2701C3800", 90),
        }],
        puts: [{
          instrument_id: "SHFE.rb2701P3800",
          name: "螺纹钢认沽",
          strike_price: 3800,
          option_class: "PUT",
          volume_multiple: 10,
          quoted: quote("SHFE.rb2701P3800", 80),
          quote: quote("SHFE.rb2701P3800", 80),
        }],
      };
    } else if (path.startsWith("/option/analytics/")) {
      body = {
        underlying: "SHFE.rb2701",
        spot: 3800,
        atm_strike: 3800,
        vol: 0.2,
        rows: [{
          instrument_id: "SHFE.rb2701C3800",
          right: "CALL",
          strike: 3800,
          time_to_expiry: 0.1,
          market_price: 90,
          implied_volatility: 0.2,
          price: 91,
          intrinsic: 0,
          time_value: 91,
          greeks: { delta: 0.5, gamma: 0.01, vega: 1, theta: -1, rho: 0.01 },
        }],
      };
    } else if (path.startsWith("/option/surface/")) {
      body = {
        underlying: "SHFE.rb2701",
        spot: 3800,
        rate: 0.02,
        dividend: 0,
        model: "european",
        steps: 120,
        expiries: surfaceRows ? [{
          expire_datetime: 2000000000,
          time_to_expiry: 0.1,
          atm_strike: 3800,
          rows: [{
            instrument_id: "SHFE.rb2701C3800",
            right: "CALL",
            strike: 3800,
            time_to_expiry: 0.1,
            market_price: 90,
            implied_volatility: 0.2,
            price: 91,
            intrinsic: 0,
            time_value: 91,
            greeks: { delta: 0.5, gamma: 0.01, vega: 1, theta: -1, rho: 0.01 },
          }],
        }] : [],
      };
    } else if (path === "/pre-insert") {
      body = { ok: true, margin: 380, commission: 2, available: 900000, max_volume: 100 };
    } else if (path === "/order") {
      body = { success: true, order_id: "r-hotkey", error: "" };
    } else if (path === "/positions/reverse") {
      body = { success: true, order_ids: ["r-reverse-close", "r-reverse-open"], errors: [] };
    } else if (path === "/positions/roll") {
      body = { success: true, order_ids: ["r-roll-close", "r-roll-open"], errors: [] };
    } else if (path === "/positions/flatten" || path === "/orders/cancel-all") {
      body = { success: true, order_ids: [], errors: [] };
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  return requests;
}

test("options UI switches to American surface and renders IV", async ({ page }) => {
  await installStableWebSocket(page);
  const requests = await mockApi(page, true);
  await page.goto("/?view=options&theme=dark");
  await expect(page.getByRole("heading", { name: /期权链/ })).toBeVisible();
  await expect(page.locator(".option-table tbody tr").first()).toBeVisible();
  await page.locator(".option-model select").selectOption("american");
  await page.getByRole("button", { name: "波动率曲面" }).click();
  await expect(page.getByRole("heading", { name: "隐含波动率曲面" })).toBeVisible();
  await expect(page.locator(".option-surface-table")).toContainText("20.00%");
  expect(
    requests.some(
      (item) => item.path.startsWith("/option/surface/") && item.search.includes("model=american"),
    ),
  ).toBe(true);

  for (const viewport of [
    { width: 1280, height: 720 },
    { width: 1024, height: 768 },
  ]) {
    await page.setViewportSize(viewport);
    const overflow = await page.evaluate(
      () => document.documentElement.scrollWidth - window.innerWidth,
    );
    expect(overflow).toBeLessThanOrEqual(1);
  }
});

test("trading UI preflights, reverses and flattens", async ({ page }) => {
  await installStableWebSocket(page);
  const requests = await mockApi(page, false);
  await page.goto("/?theme=dark");
  await expect(page.locator(".positions-table")).toContainText("SHFE.rb2701");
  await page.getByRole("button", { name: "保证金预检" }).click();
  await expect(page.locator(".ticket-message")).toContainText("预检通过");
  expect(requests.some((item) => item.path === "/pre-insert")).toBe(true);

  await page.keyboard.press("Alt+q");
  await expect
    .poll(() => requests.filter((item) => item.path === "/pre-insert").length)
    .toBeGreaterThanOrEqual(2);
  await page.keyboard.press("Alt+b");
  await expect.poll(() => requests.some((item) => item.path === "/order")).toBe(true);

  await page.locator(".column-settings-trigger").click();
  const columnDialog = page.getByRole("dialog", { name: "持仓列设置" });
  await expect(columnDialog).toBeVisible();
  await columnDialog.getByRole("checkbox", { name: "保证金" }).uncheck();
  await expect(page.locator(".positions-table th", { hasText: "保证金" })).toHaveCount(0);
  await columnDialog.getByRole("button", { name: "完成" }).click();
  await page.reload();
  await expect(page.locator(".positions-table")).toContainText("SHFE.rb2701");
  await expect(page.locator(".positions-table th", { hasText: "保证金" })).toHaveCount(0);

  await page.locator(".layout-select select").selectOption("research");
  const watchWidth = await page
    .locator(".workspace")
    .evaluate((element) => getComputedStyle(element).getPropertyValue("--watchlist-width").trim());
  expect(watchWidth).toBe("300px");

  await page.getByRole("button", { name: "反手" }).click();
  await expect(page.getByRole("dialog", { name: "反手 SHFE.rb2701" })).toBeVisible();
  await page.getByRole("button", { name: "确认执行" }).click();
  await expect.poll(() => requests.some((item) => item.path === "/positions/reverse")).toBe(true);

  await page.getByRole("button", { name: "移仓" }).click();
  const rollDialog = page.getByRole("dialog", { name: "移仓 SHFE.rb2701" });
  await expect(rollDialog).toBeVisible();
  await rollDialog.getByPlaceholder("例如 SHFE.rb2702").fill("SHFE.rb2702");
  await rollDialog.locator('.operation-field input[type="number"]').fill("1");
  await page.getByRole("button", { name: "确认执行" }).click();
  await expect.poll(() => requests.some((item) => item.path === "/positions/roll")).toBe(true);

  await page.getByRole("button", { name: "一键平仓" }).click();
  await expect(page.getByRole("dialog", { name: "一键平仓" })).toBeVisible();
  await page.getByRole("button", { name: "确认执行" }).click();
  await expect.poll(() => requests.some((item) => item.path === "/positions/flatten")).toBe(true);

  await page.getByRole("button", { name: "全撤" }).click();
  await expect(page.getByRole("dialog", { name: "全部撤单" })).toBeVisible();
  await page.getByRole("button", { name: "确认执行" }).click();
  await expect.poll(() => requests.some((item) => item.path === "/orders/cancel-all")).toBe(true);
});
