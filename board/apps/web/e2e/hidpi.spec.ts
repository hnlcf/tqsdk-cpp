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
  expect(state.railScrollHeight).toBeGreaterThan(state.railClientHeight);

  const rail = page.locator(".right-rail");
  await rail.evaluate((element) => {
    element.scrollTop = element.scrollHeight;
  });
  await expect(page.locator(".tape-panel")).toBeInViewport();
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
