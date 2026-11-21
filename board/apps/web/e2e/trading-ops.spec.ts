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
        }, {
          instrument_id: "SHFE.rb2701C3900",
          name: "螺纹钢认购",
          strike_price: 3900,
          option_class: "CALL",
          volume_multiple: 10,
          quote: quote("SHFE.rb2701C3900", 40),
        }],
        puts: [{
          instrument_id: "SHFE.rb2701P3800",
          name: "螺纹钢认沽",
          strike_price: 3800,
          option_class: "PUT",
          volume_multiple: 10,
          quoted: quote("SHFE.rb2701P3800", 80),
          quote: quote("SHFE.rb2701P3800", 80),
        }, {
          instrument_id: "SHFE.rb2701P3900",
          name: "螺纹钢认沽",
          strike_price: 3900,
          option_class: "PUT",
          volume_multiple: 10,
          quote: quote("SHFE.rb2701P3900", 140),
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
        }, {
          instrument_id: "SHFE.rb2701C3900",
          right: "CALL",
          strike: 3900,
          time_to_expiry: 0.1,
          market_price: 40,
          implied_volatility: 0.22,
          price: 41,
          intrinsic: 0,
          time_value: 41,
          greeks: { delta: 0.35, gamma: 0.008, vega: 0.8, theta: -0.8, rho: 0.008 },
        }, {
          instrument_id: "SHFE.rb2701P3900",
          right: "PUT",
          strike: 3900,
          time_to_expiry: 0.1,
          market_price: 140,
          implied_volatility: 0.24,
          price: 141,
          intrinsic: 0,
          time_value: 141,
          greeks: { delta: -0.65, gamma: 0.008, vega: 0.8, theta: -0.8, rho: -0.008 },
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
    } else if (path === "/algos") {
      body = {
        account: "default",
        algos: [{
          task_id: "algo-1",
          account: "default",
          algo: "ICEBERG",
          status: "RUNNING",
          symbol: "SHFE.rb2701",
          direction: "BUY",
          offset: "OPEN",
          target_volume: 5,
          filled_volume: 1,
          children_sent: 1,
          active_volume: 1,
          active_children: 1,
          elapsed_ms: 1200,
          message: "运行中",
        }],
      };
    } else if (path === "/algo" && request.method() === "POST") {
      const payload = JSON.parse(request.postData() ?? "{}");
      const volume = Number(payload?.order?.volume ?? 1);
      body = {
        success: true,
        task_id: "algo-2",
        account: "default",
        algo: payload?.algo ?? "ICEBERG",
        snapshot: {
          task_id: "algo-2",
          account: "default",
          algo: payload?.algo ?? "ICEBERG",
          status: "RUNNING",
          symbol: payload?.order?.instrument_id ?? "SHFE.rb2701",
          direction: payload?.order?.direction ?? "BUY",
          offset: payload?.order?.offset ?? "OPEN",
          target_volume: volume,
          filled_volume: 0,
          children_sent: 0,
          active_volume: 0,
          active_children: 0,
          elapsed_ms: 0,
          message: "已创建",
        },
      };
    } else if (path.startsWith("/algo/") && request.method() === "DELETE") {
      body = { success: true, task_id: path.slice("/algo/".length) };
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
  await expect(page.locator(".option-wing-table tbody tr").first()).toBeVisible();
  await expect(page.locator(".option-head-table th")).toHaveCount(20);
  await expect(page.locator(".option-head-table").first().locator("th")).toHaveText([
    "Vega",
    "Theta",
    "Gamma",
    "Delta",
    "持仓量",
    "成交量",
    "IV",
    "涨跌",
    "最新",
    "选",
  ]);
  await expect(page.locator(".option-head-table").nth(1).locator("th")).toHaveText([
    "选",
    "最新",
    "涨跌",
    "IV",
    "成交量",
    "持仓量",
    "Delta",
    "Gamma",
    "Theta",
    "Vega",
  ]);
  await expect(
    page.locator(".option-wing-table tbody tr:not(.option-spacer)").first().locator(".greek-cell"),
  ).toHaveCount(4);
  await expect(
    page.locator(".option-wing-table tbody tr:not(.option-spacer)").first().locator(".option-select-cell"),
  ).toHaveCount(1);
  await expect(page.locator(".option-atm-row").first()).toBeVisible();
  const strikeGap = await page.evaluate(() => {
    const call = document.querySelector(".option-wing-call .option-wing-table")?.getBoundingClientRect();
    const strike = document.querySelector(".option-head-strike")?.getBoundingClientRect();
    return call && strike ? Math.round(strike.left - call.right) : null;
  });
  expect(strikeGap).toBe(0);
  const rowAlignment = await page.evaluate(() => {
    const rects = (selector: string) =>
      Array.from(document.querySelectorAll<HTMLElement>(selector)).map((row) => {
        const rect = row.getBoundingClientRect();
        return { top: rect.top, height: rect.height };
      });
    const calls = rects(".option-wing-call tbody tr:not(.option-spacer)");
    const strikes = rects(".option-strike-table tbody tr:not(.option-spacer)");
    const puts = rects(".option-wing-put tbody tr:not(.option-spacer)");
    return calls.map((call, index) => ({
      call,
      strike: strikes[index],
      put: puts[index],
    }));
  });
  expect(rowAlignment.length).toBeGreaterThan(0);
  for (const row of rowAlignment) {
    if (!row.strike || !row.put) throw new Error("option row alignment elements missing");
    expect(Math.abs(row.call.top - row.strike.top)).toBeLessThanOrEqual(1);
    expect(Math.abs(row.put.top - row.strike.top)).toBeLessThanOrEqual(1);
    expect(Math.abs(row.call.height - row.strike.height)).toBeLessThanOrEqual(1);
    expect(Math.abs(row.put.height - row.strike.height)).toBeLessThanOrEqual(1);
  }
  const wingRange = page.getByLabel("展开或收起T型报价外侧列");
  await expect(wingRange).toBeVisible();
  const maxShift = Number(await wingRange.getAttribute("max"));
  expect(maxShift).toBeGreaterThan(0);
  await wingRange.evaluate((element) => {
    const input = element as HTMLInputElement;
    input.value = input.max;
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
  await expect
    .poll(() =>
      page.locator(".option-wing-call").evaluate((element) => element.scrollLeft),
    )
    .toBe(0);
  await expect
    .poll(() =>
      page.locator(".option-wing-put").evaluate((element) => element.scrollLeft),
    )
    .toBe(maxShift);
  await expect(page.locator(".option-kline-grid .selected-chart")).toHaveCount(2);
  expect(
    await page
      .locator(".option-kline-grid .selected-chart")
      .first()
      .evaluate((element) => element.getBoundingClientRect().height),
  ).toBeGreaterThanOrEqual(420);
  await page.getByRole("button", { name: "5m", exact: true }).click();
  await expect
    .poll(() => requests.some((item) => item.path.endsWith("/300000000000")))
    .toBe(true);
  await page
    .locator(".option-wing-call tbody tr:not(.option-spacer)")
    .nth(1)
    .locator('td[data-side="call"]')
    .first()
    .click();
  await expect(page.locator(".option-kline-grid .selected-chart").first()).toContainText(
    "SHFE.rb2701C3900",
  );
  await page.reload();
  await expect(page.getByRole("heading", { name: /期权链/ })).toBeVisible();
  await expect(page.locator(".option-kline-grid .selected-chart").first()).toContainText(
    "SHFE.rb2701C3900",
  );

  const optionChecks = page.locator(".option-select-cell input");
  await optionChecks.nth(0).check();
  await optionChecks.nth(1).check();
  await expect(page.locator(".payoff-pro")).toBeVisible();
  await expect(page.getByLabel("波动范围")).toHaveValue(/\d+/);
  await expect(page.getByLabel("IV")).toHaveValue(/\d+/);
  await expect(page.getByLabel("剩余到期天数")).toHaveValue(/\d+/);
  await expect(page.locator(".payoff-axis-text").first()).toBeVisible();
  await expect(page.locator(".payoff-line.expiry")).toHaveCount(1);
  await expect(page.locator(".payoff-line.current")).toHaveCount(1);
  const currentPathBefore = await page.locator(".payoff-line.current").getAttribute("d");
  await page.getByLabel("IV").fill("35");
  await expect
    .poll(() => page.locator(".payoff-line.current").getAttribute("d"))
    .not.toBe(currentPathBefore);
  const chartBox = await page.locator(".payoff-chart-canvas svg").boundingBox();
  expect(chartBox).not.toBeNull();
  if (chartBox) {
    await page.mouse.move(chartBox.x + chartBox.width * 0.56, chartBox.y + chartBox.height * 0.5);
  }
  await expect(page.locator(".payoff-tooltip-bg")).toBeVisible();
  await expect(page.locator(".payoff-tooltip-text").first()).toContainText("标的");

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
  await page.setViewportSize({ width: 1600, height: 1200 });
  await installStableWebSocket(page);
  const requests = await mockApi(page, false);
  await page.goto("/?theme=dark");
  await expect(page.locator(".positions-table")).toContainText("SHFE.rb2701");
  await expect(page.locator(".right-rail > .panel h2")).toHaveText([
    "行情信息",
    "分笔成交",
    "盘口",
  ]);
  await expect(page.locator(".bottom-desk-toggle strong")).toHaveText("交易面板");
  await expect(page.locator(".trade-desk-ticket .ticket")).toHaveCount(1);
  await expect(page.locator(".right-rail .ticket")).toHaveCount(0);
  const deskRatios = await page.evaluate(() => {
    const desk = document.querySelector(".bottom-desk")?.getBoundingClientRect();
    const ticket = document.querySelector(".trade-desk-ticket .ticket")?.getBoundingClientRect();
    return desk && ticket ? { ratio: ticket.width / desk.width, table: false } : null;
  });
  expect(deskRatios).not.toBeNull();
  expect(deskRatios!.ratio).toBeGreaterThan(0.19);
  expect(deskRatios!.ratio).toBeLessThan(0.26);
  const railSpacing = await page.evaluate(() => {
    const panels = [...document.querySelectorAll(".right-rail > .panel")].map((panel) =>
      panel.getBoundingClientRect(),
    );
    return panels.slice(1).map((rect, index) => rect.top - panels[index].bottom);
  });
  expect(railSpacing.every((gap) => gap >= 3 && gap <= 10)).toBe(true);

  const layoutAudit = await page.evaluate(() => {
    const rail = document.querySelector(".right-rail")?.getBoundingClientRect();
    const panels = [...document.querySelectorAll(".right-rail > .panel")].map((panel) =>
      panel.getBoundingClientRect(),
    );
    const section = document
      .querySelector(".trading-area > .trading-section")
      ?.getBoundingClientRect();
    const tradingArea = document.querySelector(".trading-area")?.getBoundingClientRect();
    const tablePanel = document.querySelector(".trading-tables")?.getBoundingClientRect();
    const tableScroll = document
      .querySelector(".trading-tables .table-scroll")
      ?.getBoundingClientRect();
    const heading = document.querySelector(".right-rail .panel-heading");
    const quoteValue = document.querySelector<HTMLElement>(".right-rail .quote-cell strong");
    const depthHead = document.querySelector<HTMLElement>(".right-rail .depth-head");
    return {
      railTopGap: rail && panels[0] ? panels[0].top - rail.top : null,
      railBottomGap: rail && panels.at(-1) ? rail.bottom - panels.at(-1)!.bottom : null,
      tableBottomGap: tablePanel && tableScroll ? tablePanel.bottom - tableScroll.bottom : null,
      sectionBottomGap: tradingArea && section ? tradingArea.bottom - section.bottom : null,
      tableScrollHeight: tableScroll?.height ?? 0,
      headingPaddingLeft: heading ? getComputedStyle(heading).paddingLeft : "",
      depthHeadPaddingLeft: depthHead ? getComputedStyle(depthHead).paddingLeft : "",
      quoteValueFontSize: quoteValue ? getComputedStyle(quoteValue).fontSize : "",
    };
  });
  expect(Math.abs(layoutAudit.railTopGap ?? 99)).toBeLessThanOrEqual(1);
  expect(Math.abs(layoutAudit.railBottomGap ?? 99)).toBeLessThanOrEqual(1);
  expect(Math.abs(layoutAudit.tableBottomGap ?? 99)).toBeLessThanOrEqual(2);
  expect(Math.abs(layoutAudit.sectionBottomGap ?? 99)).toBeLessThanOrEqual(1);
  expect(layoutAudit.tableScrollHeight).toBeGreaterThanOrEqual(280);
  expect(layoutAudit.headingPaddingLeft).toBe("10px");
  expect(layoutAudit.depthHeadPaddingLeft).toBe("10px");
  expect(layoutAudit.quoteValueFontSize).toBe("12.5px");

  const quoteBefore = await page.locator(".right-rail .quote-panel").boundingBox();
  const tapeBefore = await page.locator(".right-rail .tape-panel").boundingBox();
  const railHandle = await page.locator(".right-rail > .rail-resizer").first().boundingBox();
  if (!quoteBefore || !tapeBefore || !railHandle) throw new Error("right rail boxes missing");
  await page.mouse.move(railHandle.x + railHandle.width / 2, railHandle.y + 2);
  await page.mouse.down();
  await page.mouse.move(railHandle.x + railHandle.width / 2, railHandle.y + 52, { steps: 6 });
  await page.mouse.up();
  await expect
    .poll(async () => Math.round((await page.locator(".quote-panel").boundingBox())?.height ?? 0))
    .toBeGreaterThan(Math.round(quoteBefore.height) + 20);
  await expect
    .poll(async () => Math.round((await page.locator(".tape-panel").boundingBox())?.height ?? 0))
    .toBeLessThan(Math.round(tapeBefore.height) - 10);
  const storedWeights = await page.evaluate(() => {
    const raw = localStorage.getItem("tqsdk.workspace.layout.v1");
    return raw ? (JSON.parse(raw).rightRailWeights as number[]) : [];
  });
  expect(storedWeights).toHaveLength(3);
  expect(storedWeights[0]).toBeGreaterThan(1.2);

  const deskBefore = await page.locator(".bottom-desk").boundingBox();
  const deskHandle = await page.locator(".trade-desk-resizer").boundingBox();
  if (!deskBefore || !deskHandle) throw new Error("trade desk boxes missing");
  await page.mouse.move(deskHandle.x + deskHandle.width / 2, deskHandle.y + 2);
  await page.mouse.down();
  await page.mouse.move(deskHandle.x + deskHandle.width / 2, deskHandle.y - 58, { steps: 6 });
  await page.mouse.up();
  await expect
    .poll(async () => Math.round((await page.locator(".bottom-desk").boundingBox())?.height ?? 0))
    .toBeGreaterThan(Math.round(deskBefore.height) + 30);
  const storedDeskHeight = await page.evaluate(() => {
    const raw = localStorage.getItem("tqsdk.workspace.layout.v1");
    return raw ? Number(JSON.parse(raw).tradeDeskHeight) : 0;
  });
  expect(storedDeskHeight).toBeGreaterThan(430);

  await expect(page.locator(".ticket .quick-order")).toHaveCount(3);
  await expect(page.locator(".ticket .quick-order strong")).toHaveText(["买开", "卖开", "平仓"]);
  await expect(page.locator(".ticket-option-group > span")).toHaveText(["指令", "数量条件"]);
  await page.getByRole("button", { name: "保证金预检" }).click();
  await expect(page.locator(".ticket-message")).toContainText("预检通过");
  expect(requests.some((item) => item.path === "/pre-insert")).toBe(true);

  await page.getByRole("button", { name: "算法下单", exact: true }).click();
  const algoDialog = page.getByRole("dialog", { name: "算法下单" });
  await expect(algoDialog).toBeVisible();
  await expect(algoDialog.locator(".algo-option")).toHaveCount(3);
  await expect(algoDialog.locator(".algo-option strong")).toHaveText([
    "冰山下单",
    "高效冰山",
    "定时拆单",
  ]);
  await page.getByRole("radio", { name: /定时拆单/ }).click();
  await page.getByLabel("算法总手数").fill("5");
  await page.getByLabel("算法单笔手数").fill("2");
  await page.getByLabel("算法总时长").fill("60");
  await page.getByLabel("算法拆单间隔").fill("5");
  await expect(algoDialog).toContainText("预计子单");
  await algoDialog.getByRole("button", { name: "创建算法任务" }).click();
  await expect(algoDialog.locator(".algo-result")).toContainText("algo-2");
  const algoRequest = requests.find((item) => item.path === "/algo" && item.method === "POST");
  expect(algoRequest?.body).toContain('"algo":"TWAP"');
  expect(algoRequest?.body).toContain('"instrument_id":"SHFE.rb2701"');
  await expect(algoDialog.locator(".algo-task-row")).not.toHaveCount(0);
  await algoDialog.getByRole("button", { name: "撤销" }).first().click();
  await expect
    .poll(() => requests.some((item) => item.path === "/algo/algo-1" && item.method === "DELETE"))
    .toBe(true);
  await page.getByRole("button", { name: "关闭算法下单" }).click();
  await expect(algoDialog).toHaveCount(0);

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
  const restoredDesk = await page.locator(".bottom-desk").boundingBox();
  const restoredWeights = await page.evaluate(() => {
    const raw = localStorage.getItem("tqsdk.workspace.layout.v1");
    return raw ? (JSON.parse(raw).rightRailWeights as number[]) : [];
  });
  expect(restoredDesk).not.toBeNull();
  expect(Math.abs((restoredDesk?.height ?? 0) - storedDeskHeight)).toBeLessThanOrEqual(1);
  expect(restoredWeights[0]).toBeGreaterThan(1.2);

  await page.locator(".layout-menu-trigger").click();
  await page.locator(".layout-menu-panel select").selectOption("research");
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
