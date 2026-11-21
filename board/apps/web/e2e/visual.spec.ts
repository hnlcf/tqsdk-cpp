import { expect, test } from "@playwright/test";

test("ops page visual baseline", async ({ page }) => {
  await page.clock.setFixedTime(new Date("2026-11-16T02:30:00Z"));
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
  await page.route("**/api/trading-snapshot**", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        account: { balance: 1000000, available: 900000, margin: 100000, float_profit: 0 },
        positions: {},
        orders: {},
        trades: {},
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
      body: JSON.stringify({
        enabled: true,
        ready: true,
        accepted: 1200,
        written: 1180,
        pending: 20,
        dropped: 0,
        file: "/var/lib/tqsdk/ticks.sqlite3",
      }),
    });
  });
  await page.route("**/api/kline-cache/status", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        enabled: true,
        ready: true,
        written: 42,
        pending: 0,
        file: "/var/lib/tqsdk/klines.sqlite3",
      }),
    });
  });
  await page.route("**/api/portfolio", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        accounts: { default: { account: { balance: 1000000, available: 900000, margin: 100000 } } },
        positions: [],
        totals: { balance: 1000000, available: 900000, margin: 100000, float_profit: 0 },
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
  await expect(page.locator(".ops-card", { hasText: "网关进程" })).toContainText("ONLINE");
  await expect(page).toHaveScreenshot("ops-dark.png", {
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
});
