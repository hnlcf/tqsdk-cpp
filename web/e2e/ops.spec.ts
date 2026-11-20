import { expect, test } from "@playwright/test";

test("ops page renders gateway process metrics", async ({ page }) => {
  await page.route("**/api/readyz", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        ready: true,
        md: { connected: true, ready: true },
        td: { phase: "open", connected: true, expected_disconnect: false },
      }),
    });
  });
  await page.route("**/api/accounts", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ default: "default", accounts: [] }),
    });
  });
  await page.route("**/api/tick-cache/status", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ enabled: false, ready: false }),
    });
  });
  await page.route("**/api/kline-cache/status", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ enabled: false, ready: false }),
    });
  });
  await page.route("**/api/portfolio", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        accounts: {},
        positions: [],
        totals: { balance: 0, available: 0, margin: 0, float_profit: 0 },
      }),
    });
  });
  await page.route("**/api/metrics", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        gateway: {
          process: {
            pid: 4242,
            uptime_ms: 12345,
            "auth.requests": 7,
            "md.connects": 2,
            "md.reconnects": 1,
            "md.errors": 3,
          },
        },
      }),
    });
  });

  await page.goto("/?view=ops&theme=dark");
  await expect(page.getByRole("heading", { name: "运行状态" })).toBeVisible();
  const processCard = page.locator(".ops-card", { hasText: "网关进程" });
  await expect(processCard).toContainText("ONLINE");
  await expect(processCard).toContainText("pid 4242");
  await expect(processCard).toContainText("auth 7");
  await expect(processCard).toContainText("md reconnect 1");
  await expect(page.locator("code", { hasText: "GET /metrics" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "组合账户" })).toBeVisible();
  await expect(page.locator("code", { hasText: "GET /portfolio" })).toBeVisible();
});
