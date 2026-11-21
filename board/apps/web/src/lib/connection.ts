import { configureApi, apiBase, apiToken } from "../api/client";

/**
 * Browser-safe node connection settings.
 *
 * Precedence at startup:
 *   1. an explicit user-selected endpoint persisted in localStorage;
 *   2. the Tauri-injected endpoint (local sidecar or TQSDK_NODE_URL);
 *   3. VITE_API_BASE (defaults to the same-origin `/api` proxy).
 *
 * The token is kept only in this browser profile. It is never appended to a
 * URL: REST calls use `Authorization: Bearer` and the WebSocket handshake uses
 * the `access_token` query parameter because browsers cannot set WS headers.
 */
export interface SavedEndpoint {
  apiBase: string;
  token: string;
  savedAt: string;
}

export interface ConnectionChoice {
  /** `auto` follows the desktop launcher or Vite proxy; `remote` pins a URL. */
  mode: "auto" | "remote";
  apiBase: string;
  token: string;
}

const STORAGE_KEY = "tqsdk.board.endpoint.v1";

export function normalizeApiBase(raw: string): string | null {
  const value = raw.trim();
  if (!value) return null;
  const withScheme = /^[a-z][a-z0-9+.-]*:\/\//i.test(value) ? value : `http://${value}`;
  let url: URL;
  try {
    url = new URL(withScheme);
  } catch {
    return null;
  }
  if (url.protocol !== "http:" && url.protocol !== "https:") return null;
  if (!url.hostname || url.username || url.password) return null;
  url.hash = "";
  url.search = "";
  return url.toString().replace(/\/$/, "");
}

export function endpointHost(base: string): string {
  try {
    return new URL(base).host;
  } catch {
    return base || "同源代理";
  }
}

export function readSavedEndpoint(): SavedEndpoint | null {
  if (typeof localStorage === "undefined") return null;
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<SavedEndpoint>;
    if (typeof parsed.apiBase !== "string") return null;
    const normalized = normalizeApiBase(parsed.apiBase);
    if (!normalized) return null;
    return {
      apiBase: normalized,
      token: typeof parsed.token === "string" ? parsed.token : "",
      savedAt: typeof parsed.savedAt === "string" ? parsed.savedAt : "",
    };
  } catch {
    return null;
  }
}

export function saveRemoteEndpoint(apiBaseValue: string, token: string): SavedEndpoint {
  const normalized = normalizeApiBase(apiBaseValue);
  if (!normalized) throw new Error("请输入有效的 http(s) node 地址");
  const saved: SavedEndpoint = {
    apiBase: normalized,
    token: token.trim(),
    savedAt: new Date().toISOString(),
  };
  if (typeof localStorage !== "undefined") {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(saved));
  }
  return saved;
}

export function clearSavedEndpoint(): void {
  if (typeof localStorage !== "undefined") localStorage.removeItem(STORAGE_KEY);
}

/** Apply a user-pinned endpoint before the Solid app mounts. */
export function applySavedEndpoint(): boolean {
  const saved = readSavedEndpoint();
  if (!saved) return false;
  configureApi(saved.apiBase, saved.token);
  return true;
}

export function currentConnection(): {
  apiBase: string;
  host: string;
  remote: boolean;
  pinned: boolean;
  tokenConfigured: boolean;
} {
  const base = apiBase();
  const pinned = readSavedEndpoint() !== null;
  const remote = /^https?:\/\//i.test(base) && !/^https?:\/\/(127\.0\.0\.1|localhost)(:|\/|$)/i.test(base);
  return {
    apiBase: base,
    host: endpointHost(base),
    remote,
    pinned,
    tokenConfigured: apiToken().length > 0,
  };
}
