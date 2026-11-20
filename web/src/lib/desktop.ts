import { configureApi } from "../api/client";

interface TauriInvoke {
  invoke?: <T = unknown>(command: string, args?: Record<string, unknown>) => Promise<T>;
}

interface TauriGlobal extends TauriInvoke {
  core?: TauriInvoke;
}

interface TauriInternals extends TauriInvoke {}

interface DesktopHttpResponse {
  status: number;
  headers: Record<string, string>;
  body: string;
}

async function installDesktopFetch(
  invoke: <T = unknown>(command: string, args?: Record<string, unknown>) => Promise<T>,
  apiBase: string,
): Promise<void> {
  const nativeFetch = window.fetch.bind(window);
  window.fetch = async (input: RequestInfo | URL, init?: RequestInit) => {
    const url =
      typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
    if (!url.startsWith(`${apiBase}/`)) {
      return nativeFetch(input, init);
    }
    const initHeaders =
      init?.headers ??
      (input instanceof Request ? Object.fromEntries(input.headers.entries()) : undefined);
    const headers = Object.fromEntries(new Headers(initHeaders).entries());
    const body =
      typeof init?.body === "string"
        ? init.body
        : input instanceof Request
          ? await input.text()
          : undefined;
    const result = await invoke<DesktopHttpResponse>("desktop_http", {
      request: {
        method: init?.method ?? (input instanceof Request ? input.method : "GET"),
        url,
        headers,
        body: body || undefined,
      },
    });
    return new Response(result.body, { status: result.status, headers: result.headers });
  };
}

interface Bootstrap {
  api_base: string;
  token: string;
  runtime?: {
    ready?: boolean;
    phase?: string;
    expected_disconnect?: boolean;
  };
}

declare global {
  interface Window {
    __TAURI__?: TauriGlobal;
    __TAURI_INTERNALS__?: TauriInternals;
    __TQSDK_DESKTOP_BOOTSTRAP__?: Bootstrap;
    __TQSDK_DESKTOP_ERROR__?: string;
  }
}

/**
 * Optional Tauri bootstrapping. The normal browser build never enters this
 * path; the desktop shell starts the C++ sidecars before the WebView loads and
 * returns a loopback base URL plus a per-process token.
 */
export function isDesktop(): boolean {
  return (
    document.documentElement.dataset.desktop === "tauri" ||
    Boolean(window.__TQSDK_DESKTOP_BOOTSTRAP__) ||
    Boolean(window.__TAURI_INTERNALS__)
  );
}

export function desktopInvoke<T = unknown>(
  command: string,
  args?: Record<string, unknown>,
): Promise<T> {
  const invoke =
    window.__TAURI_INTERNALS__?.invoke ??
    window.__TAURI__?.core?.invoke ??
    window.__TAURI__?.invoke;
  if (!invoke) return Promise.reject(new Error("Tauri bridge is not available"));
  return invoke<T>(command, args);
}

export async function bootstrapDesktop(): Promise<boolean> {
  const injected = window.__TQSDK_DESKTOP_BOOTSTRAP__;
  const invoke =
    window.__TAURI__?.core?.invoke ??
    window.__TAURI__?.invoke ??
    window.__TAURI_INTERNALS__?.invoke;
  if (!injected && !invoke) return false;
  if (window.__TQSDK_DESKTOP_ERROR__) {
    throw new Error(window.__TQSDK_DESKTOP_ERROR__);
  }
  const bootstrap =
    injected ?? (await invoke!.call(window, "bootstrap_runtime")) as Bootstrap;
  if (!bootstrap?.api_base || !bootstrap?.token) {
    throw new Error("Tauri runtime bootstrap returned no API endpoint/token");
  }
  const nativeInvoke = invoke ?? window.__TAURI_INTERNALS__?.invoke;
  if (nativeInvoke) await installDesktopFetch(nativeInvoke, bootstrap.api_base);
  configureApi(bootstrap.api_base, bootstrap.token);
  document.documentElement.dataset.desktop = "tauri";

  // A tiny, non-blocking health probe makes desktop networking failures
  // visible in the desktop log. It uses the same CORS/token path as the app.
  const report = (message: string) => {
    const invoke = window.__TAURI_INTERNALS__?.invoke ?? window.__TAURI__?.core?.invoke;
    void invoke?.("desktop_diagnostic", { message }).catch(() => {});
  };
  report(`api_base=${bootstrap.api_base} origin=${window.location.origin}`);
  void fetch(`${bootstrap.api_base}/healthz`, {
    headers: { Authorization: `Bearer ${bootstrap.token}` },
  })
    .then((response) => report(`healthz status=${response.status}`))
    .catch((error) => report(`healthz error=${error instanceof Error ? error.message : String(error)}`));
  void fetch("/api/healthz")
    .then((response) => report(`relative-healthz status=${response.status}`))
    .catch((error) => report(`relative-healthz error=${error instanceof Error ? error.message : String(error)}`));
  return true;
}
