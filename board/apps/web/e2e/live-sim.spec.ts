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
  open: price - 10,
  highest: price + 4,
  lowest: price - 12,
  pre_close: price - 6,
  pre_settlement: price - 6,
  volume: 12000,
  open_interest: 68000,
  upper_limit: price + 100,
  lower_limit: price - 100,
  price_tick: 1,
  price_decs: 1,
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

async function mockRest(page: Page, shouldFailOrder: () => boolean = () => false) {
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
          "DCE.m2705": {
            instrument_id: "DCE.m2705",
            volume_long: 1,
            volume_short: 0,
            open_price_long: 3000,
            last_price: 3010,
            margin: 3000,
            float_profit: 100,
            volume_multiple: 10,
            price_decs: 0,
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
              limit_price: 3800 + (index % 3),
              insert_date_time: 1_760_000_000_000_000_000 + index * 1_000_000_000,
            },
          ]),
        ),
        trades: {
          "trade-1": {
            trade_id: "trade-1",
            instrument_id: "SHFE.rb2701",
            direction: "BUY",
            offset: "OPEN",
            price: 3800,
            volume: 2,
            trade_date_time: 1_760_000_060_000_000_000,
          },
          "trade-2": {
            trade_id: "trade-2",
            instrument_id: "SHFE.rb2701",
            direction: "SELL",
            offset: "CLOSE",
            price: 3810,
            volume: 1,
            trade_date_time: 1_760_000_060_000_000_000,
          },
          "trade-3": {
            trade_id: "trade-3",
            instrument_id: "DCE.m2705",
            direction: "BUY",
            offset: "OPEN",
            price: 3790,
            volume: 3,
            trade_date_time: 1_760_000_120_000_000_000,
          },
        },
      };
    } else if (path === "/portfolio") {
      body = {
        accounts: {},
        positions: [
          { account_id: "default", instrument_id: "SHFE.rb2701", volume_long: 2, volume_short: 0 },
          { account_id: "default", instrument_id: "DCE.m2705", volume_long: 1, volume_short: 0 },
        ],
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
    } else if (path === "/order") {
      body = shouldFailOrder()
        ? { success: false, error: "mock exchange rejected" }
        : { success: true, order_id: "mock-order-1" };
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
        (window as typeof window & { __pushOrderError?: () => void }).__pushOrderError = () => {
          this.onmessage?.({
            data: JSON.stringify({
              type: "diff",
              data: {
                orders: {
                  "mock-order-1": {
                    order_id: "mock-order-1",
                    instrument_id: "SHFE.rb2701",
                    direction: "BUY",
                    offset: "OPEN",
                    status: "FINISHED",
                    is_dead: true,
                    is_error: true,
                    last_msg: "mock async reject",
                  },
                },
              },
            }),
          });
        };
        window.setTimeout(() => {
          this.readyState = LiveSocket.OPEN;
          this.onopen?.();
          this.onmessage?.({ data: JSON.stringify({ type: "welcome" }) });
          this.timer = window.setInterval(() => this.pushDiff(), 220);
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
          open: price - 10,
          highest: price + 4,
          lowest: price - 12,
          pre_close: price - 6,
          pre_settlement: price - 6,
          volume: 12000 + this.tick,
          open_interest: 68000,
          upper_limit: price + 100,
          lower_limit: price - 100,
          price_tick: 1,
          price_decs: 1,
          volume_multiple: 10,
          instrument_name: "螺纹钢",
        };
      }

      /** Real WS quote diffs carry changed fields only, not the full quote. */
      private quoteDiff(price: number) {
        return {
          datetime: "2026-11-16 10:30:00.000000",
          last_price: price,
          volume: 12000 + this.tick,
        };
      }

      private pushDiff() {
        if (this.readyState !== LiveSocket.OPEN) return;
        const price = 3800 + Math.sin(this.tick / 3) * 8;
        const payload = {
          type: "diff",
          data: {
            quotes: Object.fromEntries(this.symbols.map((symbol) => [symbol, this.quoteDiff(price)])),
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

async function installAudioProbe(page: Page) {
  await page.addInitScript(() => {
    const knob = () => ({
      setValueAtTime() {},
      exponentialRampToValueAtTime() {},
    });
    class FakeOscillator {
      type = "sine";
      frequency = knob();
      connect() {}
      start() {
        (window as typeof window & { __toneStarts?: number }).__toneStarts =
          ((window as typeof window & { __toneStarts?: number }).__toneStarts ?? 0) + 1;
      }
      stop() {}
    }
    class FakeGain {
      gain = knob();
      connect() {}
    }
    class FakeAudioContext {
      state = "running";
      currentTime = 0;
      destination = {};
      createOscillator() {
        return new FakeOscillator();
      }
      createGain() {
        return new FakeGain();
      }
      resume() {
        return Promise.resolve();
      }
    }
    Object.defineProperty(window, "AudioContext", {
      configurable: true,
      value: FakeAudioContext,
    });
    (window as typeof window & { __toneStarts?: number }).__toneStarts = 0;
  });
}

test("live market simulation: streaming quotes and real user interactions", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  await installLiveSocket(page);
  await installAudioProbe(page);
  let failOrder = false;
  await mockRest(page, () => failOrder);
  await page.goto("/?theme=dark");
  await expect(page.locator(".symbol-title h1")).toHaveText("SHFE.rb2701");
  await expect(page.locator(".positions-table")).toContainText("SHFE.rb2701");

  const firstPrice = await page.locator(".quote-block strong").textContent();
  await expect
    .poll(() => page.locator(".quote-block strong").textContent(), { timeout: 3000 })
    .not.toBe(firstPrice);

  // WS diffs above contain only datetime/last_price/volume. Snapshot fields
  // such as open/high/low/previous settlement must survive field-level merge.
  for (const label of ["今开", "最高", "最低", "昨结", "买一", "卖一", "涨停", "跌停"]) {
    await expect(page.locator(".quote-cell", { hasText: label }).locator("strong")).not.toHaveText("—");
  }

  const positionLine = page.locator(".chart-position-line.long");
  await expect(positionLine).toContainText("多 2手 @3,750");
  await expect(positionLine).toContainText("浮盈 +");
  const chartStageBox = await page.locator(".chart-stage").first().boundingBox();
  const positionLineBox = await positionLine.boundingBox();
  expect(chartStageBox).not.toBeNull();
  expect(positionLineBox).not.toBeNull();
  expect(positionLineBox!.x - chartStageBox!.x).toBeLessThan(80);

  // Quote ticks replace the position-line data array. The tag node must stay
  // mounted (Index, not a keyed For over freshly-created objects) so hovering
  // and measurements do not race a transient DOM replacement.
  await page.evaluate(() => {
    (window as typeof window & { __positionLineNode?: Element | null }).__positionLineNode =
      document.querySelector(".chart-position-line.long");
  });
  const quoteBeforeTagUpdate = await page.locator(".quote-block strong").textContent();
  await expect
    .poll(() => page.locator(".quote-block strong").textContent(), { timeout: 3000 })
    .not.toBe(quoteBeforeTagUpdate);
  expect(
    await page.evaluate(() => {
      const original = (window as typeof window & { __positionLineNode?: Element | null })
        .__positionLineNode;
      const current = document.querySelector(".chart-position-line.long");
      return Boolean(
        original &&
          original === current &&
          original.isConnected &&
          original.getBoundingClientRect().width > 0,
      );
    }),
  ).toBe(true);

  const paneLegend = page.locator(".pane-legend").first();
  await expect(paneLegend).toBeVisible({ timeout: 5000 });
  const paneTopBefore = (await paneLegend.boundingBox())?.y ?? 0;
  await page.waitForTimeout(1200);
  const paneTopAfter = (await paneLegend.boundingBox())?.y ?? 0;
  expect(Math.abs(paneTopAfter - paneTopBefore)).toBeLessThanOrEqual(1);

  const watchColumns = await page.locator(".watch-row").evaluateAll((rows) =>
    rows.map((row) => {
      const main = row.querySelector(".watch-main")?.getBoundingClientRect();
      const price = row.querySelector(".watch-price")?.getBoundingClientRect();
      return {
        left: Math.round(main?.left ?? 0),
        right: Math.round(price?.right ?? 0),
      };
    }),
  );
  expect(new Set(watchColumns.map((column) => column.left)).size).toBe(1);
  expect(new Set(watchColumns.map((column) => column.right)).size).toBe(1);

  // Quote updates recompute position values, but the row DOM must survive so
  // CSS :hover does not flicker every tick.
  const positionRow = page
    .locator(".positions-table tbody tr", { hasText: "SHFE.rb2701" })
    .first();
  await positionRow.evaluate((row) => {
    (row as HTMLElement & { __tqStableRow?: boolean }).__tqStableRow = true;
  });
  await page.waitForTimeout(700);
  expect(
    await positionRow.evaluate((row) =>
      Boolean((row as HTMLElement & { __tqStableRow?: boolean }).__tqStableRow),
    ),
  ).toBe(true);

  // Dragging the main/sub-pane separator changes pane geometry without
  // changing the chart container, so the absolutely positioned MACD legend
  // must receive its own resize notification.
  const paneSeparator = page
    .locator('.chart-canvas tr[style*="height: 1px"] div[style*="cursor: row-resize"]')
    .last();
  const separatorBox = await paneSeparator.boundingBox();
  if (!separatorBox) throw new Error("pane separator box missing");
  const legendTopBeforeDrag = (await paneLegend.boundingBox())?.y ?? 0;
  await page.mouse.move(
    separatorBox.x + separatorBox.width / 2,
    separatorBox.y + separatorBox.height / 2,
  );
  await page.mouse.down();
  await page.mouse.move(
    separatorBox.x + separatorBox.width / 2,
    separatorBox.y + separatorBox.height / 2 + 30,
    { steps: 6 },
  );
  await page.mouse.up();
  await page.waitForTimeout(250);
  const legendTopAfterDrag = (await paneLegend.boundingBox())?.y ?? 0;
  expect(legendTopAfterDrag - legendTopBeforeDrag).toBeGreaterThan(15);

  const toneStarts = () =>
    page.evaluate(
      () => (window as typeof window & { __toneStarts?: number }).__toneStarts ?? 0,
    );
  const tonesBeforeSuccess = await toneStarts();
  await page.locator(".quick-order.buy").click();
  await expect(page.locator(".toast-success")).toContainText("已提交");
  expect(await toneStarts()).toBeGreaterThan(tonesBeforeSuccess);

  // A CTP exchange rejection arrives after the HTTP ACK. It must replace the
  // accepted toast with the real order error and play the error cue.
  const tonesBeforeAsyncError = await toneStarts();
  await page.evaluate(() => {
    (window as typeof window & { __pushOrderError?: () => void }).__pushOrderError?.();
  });
  await expect(page.locator(".toast-error")).toContainText("mock async reject");
  expect(await toneStarts()).toBeGreaterThan(tonesBeforeAsyncError);

  failOrder = true;
  const tonesBeforeFailure = await toneStarts();
  await page.locator(".quick-order.buy").click();
  await expect(page.locator(".toast-error")).toContainText("mock exchange rejected");
  expect(await toneStarts()).toBeGreaterThan(tonesBeforeFailure);
  const toastStyle = await page.locator(".toast-error").evaluate((element) => {
    const style = getComputedStyle(element);
    return { animation: style.animationName, top: element.getBoundingClientRect().top };
  });
  expect(toastStyle.animation).toBe("toast-bubble");
  expect(toastStyle.top).toBeLessThan(140);

  await page.locator(".table-tabs button", { hasText: "委托" }).click();
  expect(await page.locator(".table-scroll tbody tr").count()).toBeLessThan(100);
  await expect(page.locator(".orders-table th").first()).toContainText("datetime");
  await expect(
    page.locator(".orders-table tbody tr").first().locator("td").first(),
  ).toHaveText(/^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}$/);
  const jitterScroll = page.locator(".trading-tables .table-scroll");
  const densityBefore = await page.evaluate(() => document.documentElement.dataset.density);
  const expectedOrderRowHeight = densityBefore === "compact" ? 23 : 30;
  const renderedOrderHeights = await jitterScroll.evaluate((element) =>
    [...element.querySelectorAll("tbody tr:not(.virtual-spacer)")].map(
      (row) => row.getBoundingClientRect().height,
    ),
  );
  expect(renderedOrderHeights.length).toBeGreaterThan(0);
  renderedOrderHeights.forEach((height) => {
    expect(Math.abs(height - expectedOrderRowHeight)).toBeLessThanOrEqual(0.6);
  });
  const headerGeometry = () =>
    jitterScroll.evaluate((element) =>
      [...element.querySelectorAll("th")].map((header) => {
        const rect = header.getBoundingClientRect();
        return { x: rect.x, width: rect.width };
      }),
    );
  const headersAtTop = await headerGeometry();
  await jitterScroll.evaluate((element) => {
    element.scrollTop = element.scrollHeight;
  });
  await expect(
    page.locator(".orders-table .order-status-cell", { hasText: "mock async reject" }),
  ).toBeVisible();
  await page.waitForTimeout(100);
  const headersAtBottom = await headerGeometry();
  expect(headersAtBottom).toHaveLength(headersAtTop.length);
  headersAtBottom.forEach((header, index) => {
    expect(Math.abs(header.x - headersAtTop[index].x)).toBeLessThanOrEqual(1);
    expect(Math.abs(header.width - headersAtTop[index].width)).toBeLessThanOrEqual(1);
  });
  const renderedOrderHeightsAtBottom = await jitterScroll.evaluate((element) =>
    [...element.querySelectorAll("tbody tr:not(.virtual-spacer)")].map(
      (row) => row.getBoundingClientRect().height,
    ),
  );
  renderedOrderHeightsAtBottom.forEach((height) => {
    expect(Math.abs(height - expectedOrderRowHeight)).toBeLessThanOrEqual(0.6);
  });

  await jitterScroll.evaluate((element) => {
    element.scrollTop = 0;
  });
  await page.waitForTimeout(100);
  const orderPriceHeader = page.locator(".orders-table th", { hasText: "价格" });
  await expect(orderPriceHeader).toHaveAttribute("aria-sort", "none");
  const orderPriceSort = page.locator(".orders-table .table-sort", { hasText: "价格" });
  await orderPriceSort.click();
  await expect(orderPriceHeader).toHaveAttribute("aria-sort", "descending");
  await expect(page.locator(".orders-table tbody tr").first()).toContainText("3,802");
  await orderPriceSort.click();
  await expect(orderPriceHeader).toHaveAttribute("aria-sort", "ascending");
  await expect(page.locator(".orders-table tbody tr").first()).toContainText("3,800");

  await page.locator(".table-tabs button", { hasText: "成交" }).click();
  await expect(page.locator(".trades-table th").first()).toContainText("datetime");
  await expect(
    page.locator(".trades-table tbody tr").first().locator("td").first(),
  ).toHaveText(/^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}$/);
  const tradePriceHeader = page.locator(".trades-table th", { hasText: "价格" });
  await expect(tradePriceHeader).toHaveAttribute("aria-sort", "none");
  const tradePriceSort = page.locator(".trades-table .table-sort", { hasText: "价格" });
  await tradePriceSort.click();
  await expect(tradePriceHeader).toHaveAttribute("aria-sort", "descending");
  await expect(page.locator(".trades-table tbody tr").first()).toContainText("3,810");
  await tradePriceSort.click();
  await expect(tradePriceHeader).toHaveAttribute("aria-sort", "ascending");
  await expect(page.locator(".trades-table tbody tr").first()).toContainText("3,790");

  await page.locator(".table-tabs button", { hasText: "持仓" }).click();
  const positionDataRows = page.locator(".positions-table tbody tr:not(.virtual-spacer)");
  await expect(positionDataRows.first()).toContainText("DCE.m2705");
  const expectedPositionRowHeight = densityBefore === "compact" ? 24 : 32;
  const renderedPositionHeights = await positionDataRows.evaluateAll((rows) =>
    rows.map((row) => row.getBoundingClientRect().height),
  );
  expect(renderedPositionHeights.length).toBeGreaterThan(1);
  renderedPositionHeights.forEach((height) => {
    expect(Math.abs(height - expectedPositionRowHeight)).toBeLessThanOrEqual(0.6);
  });
  const totalHeader = page.locator(".positions-table th", { hasText: "持仓数" });
  await expect(totalHeader).toHaveAttribute("aria-sort", "none");
  const totalSort = page.locator(".positions-table .table-sort", { hasText: "持仓数" });
  await totalSort.click();
  await expect(totalHeader).toHaveAttribute("aria-sort", "descending");
  await expect(positionDataRows.first()).toContainText("SHFE.rb2701");
  await totalSort.click();
  await expect(totalHeader).toHaveAttribute("aria-sort", "ascending");
  await expect(positionDataRows.first()).toContainText("DCE.m2705");
  await totalSort.click();
  await expect(totalHeader).toHaveAttribute("aria-sort", "descending");
  await page.reload();
  await expect(page.locator(".symbol-title h1")).toHaveText("SHFE.rb2701");
  await page.locator(".table-tabs button", { hasText: "持仓" }).click();
  await expect(totalHeader).toHaveAttribute("aria-sort", "descending");
  await expect(positionDataRows.first()).toContainText("SHFE.rb2701");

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
  for (const [tabLabel, tableClass, expectedHeight] of [
    ["委托", ".orders-table", 30],
    ["持仓", ".positions-table", 32],
  ] as const) {
    await page.locator(".table-tabs button", { hasText: tabLabel }).click();
    const heights = await page
      .locator(`${tableClass} tbody tr:not(.virtual-spacer)`)
      .evaluateAll((rows) => rows.map((row) => row.getBoundingClientRect().height));
    expect(heights.length).toBeGreaterThan(0);
    heights.forEach((height) => {
      expect(Math.abs(height - expectedHeight)).toBeLessThanOrEqual(0.6);
    });
  }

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

  const reverseButton = page
    .locator(".positions-table tbody tr", { hasText: "SHFE.rb2701" })
    .getByRole("button", { name: "反手" });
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
