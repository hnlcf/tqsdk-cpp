import { expect, test } from "@playwright/test";

test("indicator picker, multi-EMA editing, output visibility and symbol casing", async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on("pageerror", (error) => pageErrors.push(error.message));

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto("/?theme=dark");
  await expect(page.locator(".symbol-title h1")).toHaveText("SHFE.rb2701");
  await expect(page.locator(".account-select select")).toBeVisible();

  const fontState = await page.evaluate(async () => {
    await document.fonts.ready;
    return {
      roboto: document.fonts.check('16px "Roboto"'),
      simsun: document.fonts.check('16px "TQ SimSun"'),
    };
  });
  expect(fontState.roboto).toBe(true);
  expect(fontState.simsun).toBe(true);

  const rail = page.locator(".right-rail");
  const railMetrics = await rail.evaluate((element) => {
    const railRect = element.getBoundingClientRect();
    const panels = Array.from(element.querySelectorAll<HTMLElement>(":scope > .panel")).map(
      (panel) => {
        const rect = panel.getBoundingClientRect();
        return { top: rect.top, bottom: rect.bottom, height: rect.height };
      },
    );
    return {
      overflowY: getComputedStyle(element).overflowY,
      scrollHeight: element.scrollHeight,
      clientHeight: element.clientHeight,
      firstTop: panels[0]?.top ?? 0,
      lastBottom: panels.at(-1)?.bottom ?? 0,
      panelHeights: panels.map((panel) => panel.height),
      railTop: railRect.top,
      railBottom: railRect.bottom,
      gaps: panels.slice(1).map((panel, index) => panel.top - panels[index].bottom),
    };
  });
  expect(railMetrics.overflowY).toBe("hidden");
  expect(railMetrics.scrollHeight).toBeLessThanOrEqual(railMetrics.clientHeight + 1);
  expect(Math.abs(railMetrics.firstTop - railMetrics.railTop)).toBeLessThanOrEqual(1);
  expect(Math.abs(railMetrics.lastBottom - railMetrics.railBottom)).toBeLessThanOrEqual(1);
  expect(railMetrics.panelHeights.every((height) => height > 80)).toBe(true);
  expect(railMetrics.gaps.every((gap) => gap >= 2 && gap <= 10)).toBe(true);
  await expect(page.locator(".right-rail .depth-panel")).toBeInViewport();
  await expect(page.locator(".trade-desk-ticket .ticket")).toBeVisible();

  const watchRowHeight = await page
    .locator(".watch-row")
    .first()
    .evaluate((element) => element.getBoundingClientRect().height);
  expect(watchRowHeight).toBeLessThanOrEqual(36);
  const watchlist = page.locator(".watchlist");
  const beforeResize = await watchlist.boundingBox();
  const leftSplitter = page.locator(".panel-resizer.vertical").first();
  const splitterBox = await leftSplitter.boundingBox();
  if (!beforeResize || !splitterBox) throw new Error("layout boxes missing");
  await page.mouse.move(splitterBox.x + 2, splitterBox.y + 60);
  await page.mouse.down();
  await page.mouse.move(splitterBox.x + 62, splitterBox.y + 60, { steps: 5 });
  await page.mouse.up();
  await expect
    .poll(async () => Math.round((await watchlist.boundingBox())?.width ?? 0))
    .toBeGreaterThan(Math.round(beforeResize.width) + 30);
  await expect(page.locator(".chart-wasm-name")).toHaveText([
    "EMA5",
    "EMA10",
    "EMA20",
    "EMA60",
    "EMA120",
    "EMA200",
  ]);
  await expect(page.locator(".pane-legend-entry", { hasText: "MACD DIF" })).toBeVisible();
  await expect(page.locator(".pane-legend-entry", { hasText: "MACD DEA" })).toBeVisible();
  await expect(page.locator(".pane-legend-entry", { hasText: "MACD HIST" })).toBeVisible();
  await expect(page.locator(".account-select select")).toHaveValue("default");
  const fiveMinute = page.getByRole("button", { name: "5m", exact: true });
  await fiveMinute.click();
  await expect(fiveMinute).toHaveClass(/active/);
  const canvas = page.locator(".chart-canvas");
  await expect(canvas).toBeVisible();
  const canvasBox = await canvas.boundingBox();
  if (!canvasBox) throw new Error("chart canvas box missing");
  const storedDrawingCount = () =>
    page.evaluate(() => {
      const all = JSON.parse(localStorage.getItem("tqsdk.chart.drawings.v1") ?? "{}") as Record<
        string,
        unknown[]
      >;
      return Object.values(all).reduce(
        (total, drawings) => total + (Array.isArray(drawings) ? drawings.length : 0),
        0,
      );
    });
  await page.mouse.move(canvasBox.x + canvasBox.width / 2, canvasBox.y + canvasBox.height / 2);
  await page.mouse.wheel(0, -240);
  await page.getByRole("button", { name: "分时", exact: true }).click();
  await expect(page.getByRole("button", { name: "分时", exact: true })).toHaveClass(/active/);
  await page.getByRole("button", { name: "1m", exact: true }).click();
  await expect(page.getByRole("button", { name: "1m", exact: true })).toHaveClass(/active/);
  await page.getByRole("button", { name: "清除画线" }).click();
  await expect.poll(storedDrawingCount).toBe(0);
  await page.getByRole("button", { name: "画趋势线" }).click();
  await page.locator(".chart-canvas").click({ position: { x: canvasBox.width * 0.35, y: canvasBox.height * 0.4 } });
  await page.waitForTimeout(700);
  await page.locator(".chart-canvas").click({ position: { x: canvasBox.width * 0.65, y: canvasBox.height * 0.6 } });
  await expect.poll(storedDrawingCount).toBe(1);
  await page.getByRole("button", { name: "清除画线" }).click();
  await expect.poll(storedDrawingCount).toBe(0);
  await page.getByRole("button", { name: "画水平线" }).click();
  await page.waitForTimeout(700);
  await page.locator(".chart-canvas").click({ position: { x: canvasBox.width / 2, y: canvasBox.height / 2 } });
  await expect.poll(storedDrawingCount).toBe(1);
  await page.reload();
  await expect.poll(storedDrawingCount).toBe(1);
  await page.getByRole("button", { name: "清除画线" }).click();
  await expect.poll(storedDrawingCount).toBe(0);

  await page.getByTitle("添加合约").click();
  const search = page.locator('.watch-add input[placeholder^="代码/名称"]');
  await expect(search).toBeVisible();
  await search.fill("ao2701");
  const suggestion = page
    .locator(".watch-suggestion")
    .filter({ has: page.locator("strong", { hasText: /^SHFE\.ao2701$/ }) })
    .first();
  await expect(suggestion).toBeVisible();
  const suggestionSymbol = ((await suggestion.locator("strong").first().textContent()) ?? "").trim();
  expect(suggestionSymbol).toBe("SHFE.ao2701");
  await suggestion.click();
  await expect(page.locator(".symbol-title h1")).toHaveText(suggestionSymbol);
  await expect(page.locator(".watch-row", { hasText: suggestionSymbol })).toBeVisible();

  await page.locator(".indicator-settings-trigger").click();
  const popover = page.locator(".indicator-popover");
  await expect(popover).toBeVisible();
  await expect(popover.locator(".indicator-picker-row")).toHaveCount(11);
  for (const name of [/^EMA 多均线/, /^MA 多均线/, /^BOLL/, /^MACD/, /^RSI/, /^ATR/, /^Donchian Channel/, /^KDJ/, /^CCI/, /^OBV/, /^VWAP/]) {
    await expect(popover.locator(".indicator-picker-row", { hasText: name }).first()).toBeVisible();
  }

  await popover.locator(".indicator-picker-row", { hasText: /^EMA 多均线/ }).first().locator(".indicator-picker-open").click();
  await expect(popover.locator(".indicator-line-config")).toHaveCount(6);
  const firstPeriod = popover
    .locator(".indicator-line-config .indicator-param-row input[type=number]")
    .first();
  await expect(firstPeriod).toHaveValue("5");
  await firstPeriod.fill("8");
  await firstPeriod.blur();
  await expect(popover.locator(".indicator-line-config select").first()).toBeVisible();
  await expect(popover.locator(".indicator-line-config input[type=color]").first()).toBeVisible();
  await popover.locator(".indicator-line-config select").first().selectOption("dashed");

  await popover.locator(".indicator-add-line").click();
  await expect(popover.locator(".indicator-line-config")).toHaveCount(7);
  await popover.locator(".indicator-line-config .table-action.danger").last().click();
  await expect(popover.locator(".indicator-line-config")).toHaveCount(6);
  await popover.locator(".indicator-back").click();
  const maRow = popover.locator(".indicator-picker-row", { hasText: /^MA 多均线/ }).first();
  const maToggle = maRow.locator(".indicator-picker-toggle input");
  await maToggle.check();
  await expect(maToggle).toBeChecked();
  await expect(maRow).toHaveClass(/active/);
  await popover.locator('.indicator-popover-head .icon-button[title="关闭"]').click();
  await expect(page.locator(".chart-wasm-name").first()).toHaveText("EMA8");
  await expect(page.locator(".chart-wasm-name", { hasText: "MA5" })).toBeVisible();

  await page.locator(".indicator-settings-trigger").click();
  const popover2 = page.locator(".indicator-popover");
  await popover2.locator(".indicator-picker-row", { hasText: /^MACD/ }).first().locator(".indicator-picker-open").click();
  const difRow = popover2.locator(".output-config-row").first();
  await difRow.locator('input[type="checkbox"]').uncheck();
  await popover2.locator('.indicator-popover-head .icon-button[title="关闭"]').click();
  await expect(page.locator(".pane-legend-entry", { hasText: "MACD DIF" })).toHaveCount(0);
  await expect(page.locator(".pane-legend-entry", { hasText: "MACD HIST" })).toBeVisible();

  await page.reload();
  await expect
    .poll(async () => Math.round((await page.locator(".watchlist").boundingBox())?.width ?? 0))
    .toBeGreaterThan(Math.round(beforeResize.width) + 30);
  await expect(page.locator(".chart-wasm-name").first()).toHaveText("EMA8");
  await expect(page.locator(".chart-wasm-name", { hasText: "MA5" })).toBeVisible();
  await expect(page.locator(".pane-legend-entry", { hasText: "MACD DIF" })).toHaveCount(0);

  await page.locator(".indicator-settings-trigger").click();
  const restored = page.locator(".indicator-popover");
  await restored.locator(".indicator-picker-row", { hasText: /^EMA 多均线/ }).first().locator(".indicator-picker-open").click();
  await expect(
    restored.locator(".indicator-line-config .indicator-param-row input[type=number]").first(),
  ).toHaveValue("8");
  await expect(restored.locator(".indicator-line-config select").first()).toHaveValue("dashed");

  expect(pageErrors).toEqual([]);
});

test("layout menu, footer metrics, collapsible desk and watchlist drag", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto("/?theme=light");
  await expect(page.locator(".brand-mark")).toBeVisible();
  await expect(page.locator(".brand strong")).toHaveCount(0);
  await expect(page.locator(".footer-account")).toContainText("权益");
  await expect(page.locator(".footer")).not.toContainText("SolidJS");

  await page.locator(".layout-menu-trigger").click();
  await expect(page.locator(".layout-menu-panel")).toBeVisible();
  await expect(page.getByLabel("切换密度")).toBeVisible();
  await expect(page.getByLabel("切换专注图表")).toBeVisible();
  await page.locator(".layout-menu-trigger").click();

  const firstSymbol = (await page.locator(".watch-row").first().locator("strong").first().textContent()) ?? "";
  await page.locator(".watch-row").first().dragTo(page.locator(".watch-row").nth(2));
  await expect(page.locator(".watch-row").nth(2).locator("strong").first()).toHaveText(firstSymbol);

  await page.locator(".bottom-desk-toggle").click();
  await expect(page.locator(".trading-area")).toHaveCount(0);
  await page.locator(".bottom-desk-toggle").click();
  await expect(page.locator(".trading-area")).toHaveCount(1);

  const tableGeometry = await page
    .locator(".trading-area .trading-tables .table-scroll")
    .evaluate((element) => ({
      height: element.getBoundingClientRect().height,
      overflowY: getComputedStyle(element).overflowY,
    }));
  expect(tableGeometry.height).toBeGreaterThanOrEqual(190);
  expect(tableGeometry.overflowY).toBe("auto");
});
