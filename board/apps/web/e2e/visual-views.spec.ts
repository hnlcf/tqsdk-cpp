import { expect, test } from "@playwright/test";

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
  upper_limit: price + 100,
  lower_limit: price - 100,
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

async function stableApi(page: any) {
  await page.route("**/*", async (route: any) => {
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
    } else if (path === "/trading-snapshot") {
      body = {
        account: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 0 },
        positions: {},
        orders: {},
        trades: {},
      };
    } else if (path === "/portfolio") {
      body = {
        accounts: { default: { account: { balance: 1_000_000, available: 900_000, margin: 100_000 } } },
        positions: [],
        totals: { balance: 1_000_000, available: 900_000, margin: 100_000, float_profit: 0 },
      };
    } else if (path.startsWith("/quote/")) {
      body = quote(path.slice("/quote/".length), 3800);
    } else if (path.startsWith("/kline/")) {
      body = { symbol: path.split("/")[2], duration_ns: 60_000_000_000, bars };
    } else if (path === "/tick-cache/status") {
      body = { enabled: true, ready: true, accepted: 10, written: 10, pending: 0, dropped: 0, file: "/tmp/ticks.sqlite3" };
    } else if (path === "/kline-cache/status") {
      body = { enabled: true, ready: true, written: 12, pending: 0, file: "/tmp/klines.sqlite3" };
    } else if (path === "/metrics") {
      body = { gateway: { process: { pid: 4242, uptime_ms: 12345, "auth.requests": 1 } } };
    } else if (path.startsWith("/catalog/instruments")) {
      body = {
        instruments: [
          { instrument_id: "SHFE.rb2701", name: "螺纹钢", exchange_id: "SHFE", last_price: 3800, pre_volume: 12345, open_interest: 67890 },
          { instrument_id: "DCE.v2701", name: "PVC", exchange_id: "DCE", last_price: 5000, pre_volume: 8000, open_interest: 40000 },
          { instrument_id: "CZCE.MA701", name: "甲醇", exchange_id: "CZCE", last_price: 3200, pre_volume: 7000, open_interest: 30000 },
        ],
        count: 3,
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
        underlying_contract: { instrument_id: "SHFE.rb2701", name: "螺纹钢" },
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
          quote: quote("SHFE.rb2701P3800", 80),
        }],
      };
    } else if (path.startsWith("/option/analytics/")) {
      body = {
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
        }, {
          instrument_id: "SHFE.rb2701P3800",
          right: "PUT",
          strike: 3800,
          time_to_expiry: 0.1,
          market_price: 80,
          implied_volatility: 0.21,
          price: 81,
          intrinsic: 0,
          time_value: 81,
          greeks: { delta: -0.5, gamma: 0.01, vega: 1, theta: -1, rho: -0.01 },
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
        expiries: [],
      };
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
}

async function installStableWebSocket(page: any) {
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
      constructor(_url: string) {
        window.setTimeout(() => {
          this.readyState = StableSocket.OPEN;
          this.onopen?.();
        }, 10);
      }
      send(_data: string | ArrayBuffer) {}
      close() {
        this.readyState = StableSocket.CLOSED;
        this.onclose?.();
      }
    }
    Object.defineProperty(window, "WebSocket", { value: StableSocket, configurable: true });
  });
}

async function screenshotStable(page: any, path: string, name: string) {
  await page.clock.setFixedTime(new Date("2026-11-16T02:30:00Z"));
  await installStableWebSocket(page);
  await stableApi(page);
  await page.goto(path);
  await page.waitForTimeout(300);
  await expect(page).toHaveScreenshot(name, {
    fullPage: true,
    mask: [
      page.locator(".ops-heading-actions .muted"),
      page.locator(".topbar-meta"),
      page.locator(".account-select"),
      page.locator(".account-strip"),
      page.locator(".stream-reconnect"),
      page.locator(".footer"),
    ],
    maskColor: "#0f141a",
    animations: "disabled",
  });
}

test("terminal visual baseline", async ({ page }) => {
  await screenshotStable(page, "/?theme=dark", "terminal-dark.png");
});

test("futures visual baseline", async ({ page }) => {
  await screenshotStable(page, "/?view=futures&theme=dark", "futures-dark.png");
});

test("options visual baseline", async ({ page }) => {
  await screenshotStable(page, "/?view=options&theme=dark", "options-dark.png");
});
