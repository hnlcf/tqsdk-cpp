import { apiBase, configureApi } from "../api/client";
import { readSavedEndpoint } from "./connection";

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

interface DesktopProbeResponse {
  status: number;
  ready?: number | null;
}

async function installDesktopFetch(
  invoke: <T = unknown>(command: string, args?: Record<string, unknown>) => Promise<T>,
): Promise<void> {
  const nativeFetch = window.fetch.bind(window);
  window.fetch = async (input: RequestInfo | URL, init?: RequestInit) => {
    const url =
      typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
    const base = apiBase();
    if (!base.startsWith("http") || !url.startsWith(`${base}/`)) {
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
  mode?: "local" | "remote" | string;
  runtime?: {
    mode?: string;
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
 * path; the desktop shell either starts the C++ sidecars or reads a remote node
 * URL from TQSDK_NODE_URL / connection.json, then injects the endpoint and
 * token before the WebView loads.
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

export async function registerDesktopEndpoint(base: string): Promise<void> {
  if (!isDesktop()) return;
  await desktopInvoke("desktop_register_endpoint", { url: base });
}

/** Persist the endpoint used by the next desktop launch. */
export async function saveDesktopConnection(
  mode: "auto" | "remote",
  base = "",
  token = "",
): Promise<void> {
  if (!isDesktop()) return;
  await desktopInvoke("desktop_save_connection", {
    mode: mode === "remote" ? "remote" : "local",
    apiBase: base || undefined,
    token: token || undefined,
  });
}

/** Restart the local supervisor or re-read the remote connection file. */
export async function restartDesktopRuntime(): Promise<void> {
  if (!isDesktop()) return;
  await desktopInvoke("restart_runtime");
}

/** Probe a node before saving; browser falls back to a direct healthz request. */
export async function probeNodeEndpoint(
  base: string,
  token: string,
): Promise<DesktopProbeResponse> {
  if (isDesktop()) {
    return desktopInvoke<DesktopProbeResponse>("desktop_probe_endpoint", { url: base, token });
  }
  const response = await fetch(`${base}/healthz`, {
    headers: token.trim() ? { Authorization: `Bearer ${token.trim()}` } : undefined,
  });
  return { status: response.status };
}

export async function bootstrapDesktop(): Promise<boolean> {
  const injected = window.__TQSDK_DESKTOP_BOOTSTRAP__;
  const invoke =
    window.__TAURI__?.core?.invoke ??
    window.__TAURI__?.invoke ??
    window.__TAURI_INTERNALS__?.invoke;
  if (!injected && !invoke) return false;
  const nativeInvoke = invoke ?? window.__TAURI_INTERNALS__?.invoke;
  if (nativeInvoke) await installDesktopFetch(nativeInvoke);
  document.documentElement.dataset.desktop = "tauri";
  const pinned = readSavedEndpoint();

  // A previous launch may have failed only because local sidecars were absent
  // while the user had pinned a remote node. Keep that usable path alive.
  if (window.__TQSDK_DESKTOP_ERROR__) {
    if (!pinned) throw new Error(window.__TQSDK_DESKTOP_ERROR__);
    configureApi(pinned.apiBase, pinned.token);
    await nativeInvoke?.("desktop_register_endpoint", { url: apiBase() }).catch(() => {});
    return true;
  }

  let bootstrap = injected;
  if (invoke) {
    try {
      bootstrap = (await invoke.call(window, "bootstrap_runtime")) as Bootstrap;
    } catch (error) {
      if (!bootstrap) throw error;
    }
  }
  if (!bootstrap?.api_base) {
    throw new Error("Tauri runtime bootstrap returned no API endpoint");
  }
  // A user-pinned remote endpoint survives WebView reloads and takes precedence
  // over the injected local sidecar. Clearing it in 连接设置 returns to auto.
  configureApi(pinned?.apiBase ?? bootstrap.api_base, pinned?.token ?? bootstrap.token);
  if (nativeInvoke) {
    await nativeInvoke("desktop_register_endpoint", { url: apiBase() }).catch(() => {});
  }

  // A tiny, non-blocking health probe makes desktop networking failures
  // visible in the desktop log. It uses the same CORS/token path as the app.
  const report = (message: string) => {
    const logger = window.__TAURI_INTERNALS__?.invoke ?? window.__TAURI__?.core?.invoke;
    void logger?.("desktop_diagnostic", { message }).catch(() => {});
  };
  report(
    `api_base=${apiBase()} mode=${pinned ? "pinned" : (bootstrap.mode ?? "local")} origin=${window.location.origin}`,
  );
  void fetch(`${apiBase()}/healthz`, {
    headers: { Authorization: `Bearer ${pinned?.token ?? bootstrap.token}` },
  })
    .then((response) => report(`healthz status=${response.status}`))
    .catch((error) =>
      report(`healthz error=${error instanceof Error ? error.message : String(error)}`),
    );
  return true;
}
