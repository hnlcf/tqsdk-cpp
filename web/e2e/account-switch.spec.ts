import { expect, test } from "@playwright/test";

test("account switch keeps a scoped selection in the terminal", async ({ page }) => {
  await page.route("**/api/accounts", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        default: "default",
        accounts: [
          { account_id: "default", ready: true },
          { account_id: "B", ready: true },
        ],
      }),
    });
  });

  await page.goto("/?theme=dark");
  const select = page.locator(".account-select select");
  await expect(select).toHaveCount(1);
  await expect(select.locator("option")).toHaveCount(2);
  await select.selectOption("B");
  await expect(select).toHaveValue("B");
  await expect(page.locator(".stream-reconnect")).toBeVisible();
});
