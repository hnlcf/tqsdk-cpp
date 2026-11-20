import { chromium } from "@playwright/test";
import fs from "node:fs/promises";
import path from "node:path";

const baseUrl = process.env.TQSDK_WEB_URL ?? "http://127.0.0.1:5173";
const webUrl = baseUrl.includes("?") ? baseUrl : `${baseUrl}?theme=dark`;
const outDir = process.env.TQSDK_UI_OUT ?? "artifacts/web_ui_live";
const executablePath = process.env.TQSDK_CHROME_PATH ?? "/usr/bin/google-chrome";
const timeout = Number(process.env.TQSDK_UI_TIMEOUT_MS ?? "15000");

await fs.mkdir(outDir, { recursive: true });
const browser = await chromium.launch({
  executablePath,
  headless: true,
  args: ["--no-sandbox", "--disable-gpu"],
});
const context = await browser.newContext({
  viewport: { width: 1440, height: 900 },
  recordVideo: { dir: outDir, size: { width: 1440, height: 900 } },
});
const page = await context.newPage();
const pageErrors = [];
const consoleErrors = [];
const failedResponses = [];
page.on("pageerror", (error) => pageErrors.push(error.message));
page.on("response", (response) => {
  const status = response.status();
  const url = response.url();
  // /readyz intentionally returns 503 during the CTP settlement window.
  if (status >= 400 && !(status === 503 && url.includes("/readyz"))) {
    failedResponses.push(`${status} ${url}`);
  }
});
page.on("console", (message) => {
  if (message.type() === "error") consoleErrors.push(message.text());
});

const started = Date.now();
const result = {
  url: webUrl,
  startedAt: new Date().toISOString(),
  title: "",
  ready: false,
  accountVisible: false,
  workspaceVisible: false,
  errors: [],
  screenshots: [],
  video: "",
  durationMs: 0,
};

try {
  await page.goto(webUrl, { waitUntil: "domcontentloaded", timeout });
  await page.locator(".brand strong").waitFor({ timeout });
  result.title = await page.title();
  result.workspaceVisible = await page.locator(".workspace").isVisible().catch(() => false);
  result.accountVisible = await page.locator(".account-select").isVisible().catch(() => false);

  const ready = await page.evaluate(async () => {
    const response = await fetch("/api/readyz");
    return { status: response.status, body: await response.json().catch(() => null) };
  });
  // /readyz uses 503 while TD is intentionally disconnected for settlement.
  // For a read-only UI acceptance, TCP/HTTP reachability is enough; keep the
  // detailed trading-ready state separately.
  result.ready = ready.status === 200 || ready.status === 503;
  result.tradingReady = Boolean(ready.body?.ready);
  result.readyz = ready;

  const screenshot = path.join(outDir, "terminal.png");
  await page.screenshot({ path: screenshot, fullPage: true });
  result.screenshots.push(screenshot);

  // Real user smoke: switch layout, open the columns chooser, and exercise
  // the read-only account selector. No synthetic trading request is sent.
  const layout = page.locator(".layout-select select");
  if (await layout.count()) {
    await layout.selectOption("compact").catch(() => {});
  }
  const columns = page.locator(".column-settings-trigger");
  if (await columns.count()) {
    await columns.click();
    await page.waitForTimeout(100);
    await page.keyboard.press("Escape");
  }
  await page.locator(".account-select select").selectOption({ index: 0 }).catch(() => {});
  await page.waitForTimeout(200);
} catch (error) {
  result.errors.push(error instanceof Error ? error.message : String(error));
} finally {
  result.pageErrors = pageErrors;
  result.consoleErrors = consoleErrors;
  result.failedResponses = failedResponses;
  result.durationMs = Date.now() - started;
  const video = page.video();
  await page.close().catch(() => {});
  if (video) {
    result.video = await video.path().catch(() => "");
  }
  await context.close();
  await browser.close();
  await fs.writeFile(path.join(outDir, "result.json"), JSON.stringify(result, null, 2));
}

console.log(JSON.stringify(result, null, 2));
process.exit(
  result.errors.length || pageErrors.length || failedResponses.length || !result.ready ? 1 : 0,
);
