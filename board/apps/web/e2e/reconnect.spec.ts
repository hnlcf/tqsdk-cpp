import { expect, test } from "@playwright/test";

test("shows an explicit reconnect state when the market stream drops", async ({ page }) => {
  await page.addInitScript(() => {
    class OfflineSocket {
      static readonly OPEN = 1;
      static readonly CLOSED = 3;
      readyState = 0;
      binaryType = "arraybuffer";
      onmessage: ((event: { data: string | ArrayBuffer }) => void) | null = null;
      onclose: (() => void) | null = null;
      onerror: (() => void) | null = null;
      constructor(public readonly url: string) {
        window.setTimeout(() => {
          this.readyState = OfflineSocket.CLOSED;
          this.onclose?.();
        }, 20);
      }
      send(_data: string | ArrayBuffer) {}
      close() {
        this.readyState = OfflineSocket.CLOSED;
        this.onclose?.();
      }
    }
    Object.defineProperty(window, "WebSocket", { value: OfflineSocket, configurable: true });
  });

  await page.goto("/?theme=dark");
  const banner = page.locator(".stream-reconnect");
  await expect(banner).toBeVisible();
  await expect(banner).toContainText(/自动重连/);
});
