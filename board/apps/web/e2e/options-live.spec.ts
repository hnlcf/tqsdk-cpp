import { expect, test } from "@playwright/test";

// Live smoke against the real node/archive backend through the Vite proxy.
// Run with: TQSDK_LIVE_E2E=1 pnpm --dir board --filter tqsdk-board e2e
test.skip(
  process.env.TQSDK_LIVE_E2E !== "1",
  "set TQSDK_LIVE_E2E=1 with a running TQSDK node to execute live options E2E",
);

test("live options desk loads chain, analytics and volatility surface", async ({ page }) => {
  test.setTimeout(75_000);
  const pageErrors: string[] = [];
  page.on("pageerror", (error) => pageErrors.push(error.message));

  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto("/?view=options&theme=dark");
  await expect(page.getByRole("heading", { name: /期权链/ })).toBeVisible();

  const selects = page.locator(".option-selectors select");
  await expect(selects).toHaveCount(3);
  await expect
    .poll(async () => selects.nth(1).locator("option[value=rb]").count(), { timeout: 25_000 })
    .toBe(1);
  await selects.nth(0).selectOption("SHFE");
  await selects.nth(1).selectOption("rb");
  await expect
    .poll(async () => selects.nth(2).locator("option[value='SHFE.rb2701']").count(), {
      timeout: 20_000,
    })
    .toBe(1);
  await selects.nth(2).selectOption("SHFE.rb2701");

  const rows = page.locator(".option-wing-table tbody tr:not(.option-spacer)");
  await expect(rows.first()).toBeVisible({ timeout: 25_000 });
  expect(await rows.count()).toBeGreaterThan(0);
  await expect(page.locator(".option-atm-row").first()).toBeVisible({ timeout: 25_000 });

  await expect
    .poll(async () => page.locator(".option-summary").innerText(), { timeout: 25_000 })
    .toMatch(/平值行权价\s*\d+/);
  await expect
    .poll(async () => page.locator(".option-summary").innerText(), { timeout: 25_000 })
    .toMatch(/平值隐波\s*\d+(\.\d+)?%/);
  await expect
    .poll(
      async () =>
        page
          .locator(".option-wing-table .greek-cell")
          .evaluateAll((cells) =>
            cells.some((cell) => /-?\d+(\.\d+)?/.test(cell.textContent ?? "")),
          ),
      { timeout: 25_000 },
    )
    .toBe(true);
  await expect(page.locator(".option-toolbar .source-badge")).toContainText("实时行情", {
    timeout: 25_000,
  });

  await page.getByRole("button", { name: "波动率曲面" }).click();
  const surfaceRows = page.locator(".option-surface-table tbody tr");
  await expect(surfaceRows.first()).toBeVisible({ timeout: 25_000 });
  expect(await surfaceRows.count()).toBeGreaterThan(0);
  await expect(page.locator(".option-surface-panel")).toContainText("欧式 BS");
  await expect(page.locator(".option-surface-table")).toContainText(/CALL|PUT/);
  await expect(page.locator(".option-surface-panel .empty-state")).toHaveCount(0);
  await expect(page.locator(".option-toolbar .source-badge")).toContainText("实时行情");

  expect(pageErrors).toEqual([]);
});
