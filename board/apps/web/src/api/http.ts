let runtimeBase = ((import.meta.env.VITE_API_BASE as string | undefined) ?? "/api").replace(/\/$/, "");
let runtimeToken = (import.meta.env.VITE_API_TOKEN as string | undefined) ?? "";

/** Live module binding; the Tauri bootstrap can replace it before render. */
export let API_BASE = runtimeBase;

export function configureApi(base: string, token = ""): void {
  runtimeBase = base.replace(/\/$/, "");
  runtimeToken = token;
  API_BASE = runtimeBase;
}

export function apiToken(): string {
  return runtimeToken;
}

/** Effective REST/WS base as a normal string (not a live binding). */
export function apiBase(): string {
  return runtimeBase;
}

export const WS_ENCODING: "json" | "msgpack" =
  (import.meta.env.VITE_WS_ENCODING as string | undefined) === "msgpack" ? "msgpack" : "json";

export function authHeaders(): Record<string, string> {
  return runtimeToken ? { Authorization: `Bearer ${runtimeToken}` } : {};
}

export function wsUrl(
  account?: string,
  encoding: "json" | "msgpack" = "json",
): string {
  let url: string;
  if (runtimeBase.startsWith("http://") || runtimeBase.startsWith("https://")) {
    url = runtimeBase.replace(/^http/, "ws") + "/stream";
  } else {
    const scheme = window.location.protocol === "https:" ? "wss:" : "ws:";
    url = `${scheme}//${window.location.host}${runtimeBase}/stream`;
  }
  const query = new URLSearchParams();
  if (account) query.set("account", account);
  if (encoding === "msgpack") query.set("encoding", "msgpack");
  if (runtimeToken) query.set("token", runtimeToken);
  const suffix = query.toString();
  return suffix ? `${url}?${suffix}` : url;
}

export async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(`${runtimeBase}${path}`, {
    ...init,
    headers: {
      Accept: "application/json",
      ...authHeaders(),
      ...(init?.headers ?? {}),
    },
  });
  const text = await response.text();
  let body: unknown;
  if (text) {
    try {
      body = JSON.parse(text);
    } catch {
      body = { error: text };
    }
  }
  if (!response.ok) {
    const message =
      body && typeof body === "object" && "error" in body
        ? String((body as { error?: unknown }).error)
        : `${response.status} ${response.statusText}`;
    throw new Error(message);
  }
  return body as T;
}
