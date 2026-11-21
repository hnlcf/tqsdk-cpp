import { expect, test } from "@playwright/test";

test.use({
  viewport: { width: 1440, height: 900 },
  deviceScaleFactor: 1.5,
});

test("HiDPI desktop viewport fits the terminal and loads bundled fonts", async ({ page }) => {
  await page.goto("/?theme=dark");
  await expect(page.locator(".symbol-title h1")).toHaveText("SHFE.rb2701");

  const state = await page.evaluate(async () => {
    await document.fonts.ready;
    const rail = document.querySelector<HTMLElement>(".right-rail");
    const chart = document.querySelector<HTMLElement>(".chart-shell");
    return {
      devicePixelRatio: window.devicePixelRatio,
      documentWidth: document.documentElement.scrollWidth,
      documentHeight: document.documentElement.scrollHeight,
      viewportWidth: window.innerWidth,
      viewportHeight: window.innerHeight,
      roboto: document.fonts.check('16px "Roboto"'),
      simsun: document.fonts.check('16px "TQ SimSun"'),
      railClientHeight: rail?.clientHeight ?? 0,
      railScrollHeight: rail?.scrollHeight ?? 0,
      chartHeight: chart?.clientHeight ?? 0,
    };
  });

  expect(state.devicePixelRatio).toBeGreaterThan(1);
  expect(state.documentWidth).toBeLessThanOrEqual(state.viewportWidth + 1);
  expect(state.documentHeight).toBeLessThanOrEqual(state.viewportHeight + 1);
  expect(state.roboto).toBe(true);
  expect(state.simsun).toBe(true);
  expect(state.chartHeight).toBeGreaterThanOrEqual(300);
  expect(state.railScrollHeight).toBeLessThanOrEqual(state.railClientHeight + 1);

  const railFill = await page.evaluate(() => {
    const rail = document.querySelector(".right-rail")?.getBoundingClientRect();
    const depth = document.querySelector(".right-rail .depth-panel")?.getBoundingClientRect();
    return rail && depth ? { bottomGap: rail.bottom - depth.bottom, depthHeight: depth.height } : null;
  });
  expect(railFill).not.toBeNull();
  expect(Math.abs(railFill!.bottomGap)).toBeLessThanOrEqual(1);
  expect(railFill!.depthHeight).toBeGreaterThan(80);
  await expect(page.locator(".right-rail .depth-panel")).toBeInViewport();
  await expect(page.locator(".trade-desk-ticket .ticket")).toBeVisible();
});

test("narrow desktop wraps chart tools without vertical text or overflow", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 900 });
  await page.goto("/?theme=dark");
  await expect(page.locator(".symbol-title h1")).toHaveText("SHFE.rb2701");

  const state = await page.evaluate(() => {
    const buttons = Array.from(document.querySelectorAll<HTMLElement>(".chart-toolbar button"));
    return {
      documentWidth: document.documentElement.scrollWidth,
      documentHeight: document.documentElement.scrollHeight,
      viewportWidth: window.innerWidth,
      viewportHeight: window.innerHeight,
      toolbarButtonHeight: Math.max(...buttons.map((button) => button.getBoundingClientRect().height)),
    };
  });

  expect(state.documentWidth).toBeLessThanOrEqual(state.viewportWidth + 1);
  expect(state.documentHeight).toBeLessThanOrEqual(state.viewportHeight + 1);
  expect(state.toolbarButtonHeight).toBeLessThan(40);
});
