import { apiBase } from "./http";

/**
 * Browser-side admin API client.
 *
 * The admin token is kept only in this browser profile (localStorage) and is
 * sent as `x-tqsdk-admin-token`. The default base is `/admin-api` (Vite dev
 * proxy) or the node's loopback admin port derived from an explicit remote
 * node endpoint. Users can override both base and token on the admin page.
 */
export interface AdminConfig {
  base: string;
  token: string;
  savedAt?: string;
}

export interface AdminAuditEntry {
  ts_ms?: number;
  method?: string;
  path?: string;
  status?: number;
  auth?: boolean;
}

export interface AdminHost {
  id: string;
  socket?: string;
  url?: string;
  has_token?: boolean;
  agent_tls?: unknown;
  gateway_tls?: unknown;
}

export interface AdminGatewayEndpoint {
  transport?: string;
  socket?: string;
  host?: string;
  port?: number;
  tls?: boolean;
  [key: string]: unknown;
}

export interface AdminGateway {
  id: string;
  role?: string;
  ownership?: string;
  host?: string;
  gateway_kind?: string;
  endpoint?: AdminGatewayEndpoint | string | null;
  config_tls?: boolean;
  state?: string;
  pid?: number | null;
  restarts?: number;
  last_error?: string;
  message?: string;
  config_version?: number;
  [key: string]: unknown;
}

export interface AdminAccount {
  id: string;
  label?: string;
  td_gateway?: string;
  md_gateway?: string;
  primary?: boolean;
  active?: boolean;
  ready?: boolean;
  md_ready?: boolean;
  td_ready?: boolean;
  phase?: string;
  expected_disconnect?: boolean;
  error?: string;
  [key: string]: unknown;
}

export interface AdminStatus {
  ok?: boolean;
  controller_id?: string;
  primary_account?: string;
  shared_md_gateway?: string;
  md?: Record<string, unknown>;
  hosts?: number;
  gateways?: number;
  accounts?: string[];
  archive_url?: string;
  catalog?: Record<string, unknown>;
}

export interface AdminAccountsResponse {
  default?: string;
  shared_md_gateway?: string;
  accounts: AdminAccount[];
}

export interface AdminAuditResponse {
  entries: AdminAuditEntry[];
}

export interface ArchiveStatusResponse {
  base_url?: string;
  health?: Record<string, unknown>;
  status?: Record<string, unknown> | null;
  tick?: Record<string, unknown> | null;
}

export class AdminApiError extends Error {
  constructor(
    public readonly status: number,
    message: string,
  ) {
    super(message);
    this.name = "AdminApiError";
  }
}

const ADMIN_STORAGE_KEY = "tqsdk.board.admin.v1";

export function normalizeAdminBase(raw: string): string | null {
  const value = raw.trim();
  if (!value) return null;
  if (value.startsWith("/")) {
    if (value.length <= 1) return null;
    return value.replace(/\/+$/, "");
  }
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

export function defaultAdminBase(): string {
  const api = apiBase();
  if (/^https?:\/\//i.test(api)) {
    try {
      const url = new URL(api);
      // Admin defaults to 18084; archived uses 18093 and public serve 18081.
      url.port = "18084";
      url.pathname = "";
      url.search = "";
      url.hash = "";
      return url.toString().replace(/\/$/, "");
    } catch {
      return "/admin-api";
    }
  }
  return "/admin-api";
}

export function readAdminConfig(): AdminConfig {
  const fallback: AdminConfig = { base: defaultAdminBase(), token: "" };
  if (typeof localStorage === "undefined") return fallback;
  try {
    const raw = localStorage.getItem(ADMIN_STORAGE_KEY);
    if (!raw) return fallback;
    const parsed = JSON.parse(raw) as Partial<AdminConfig>;
    const base = typeof parsed.base === "string" ? normalizeAdminBase(parsed.base) : null;
    if (!base) return fallback;
    return {
      base,
      token: typeof parsed.token === "string" ? parsed.token.trim() : "",
      savedAt: typeof parsed.savedAt === "string" ? parsed.savedAt : undefined,
    };
  } catch {
    return fallback;
  }
}

export function saveAdminConfig(baseValue: string, token: string): AdminConfig {
  // Validation is centralized in normalizeAdminBase; admin tokens may be empty
  // while the user is still configuring the page.

  const base = normalizeAdminBase(baseValue);
  if (!base) throw new Error("请输入有效的 admin 地址（http(s)://host:18084 或 /admin-api）");
  const saved: AdminConfig = {
    base,
    token: token.trim(),
    savedAt: new Date().toISOString(),
  };
  if (typeof localStorage !== "undefined") {
    localStorage.setItem(ADMIN_STORAGE_KEY, JSON.stringify(saved));
  }
  return saved;
}

export function clearAdminConfig(): void {
  if (typeof localStorage !== "undefined") localStorage.removeItem(ADMIN_STORAGE_KEY);
}

function adminUrl(config: AdminConfig, path: string): string {
  if (config.base.startsWith("/")) return `${config.base}${path}`;
  return `${config.base.replace(/\/$/, "")}${path}`;
}

function adminHeaders(config: AdminConfig, extra?: RequestInit["headers"]): HeadersInit {
  return {
    Accept: "application/json",
    "x-tqsdk-admin-token": config.token,
    ...(extra ?? {}),
  };
}

async function adminFetch<T>(config: AdminConfig, path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(adminUrl(config, path), {
    ...init,
    headers: adminHeaders(config, init?.headers),
  });
  const text = await response.text();
  let body: unknown;
  if (text) {
    try {
      body = JSON.parse(text);
    } catch {
      body = undefined;
    }
  }
  if (!response.ok) {
    const message =
      body && typeof body === "object" && "error" in body
        ? String((body as { error?: unknown }).error)
        : `${response.status} ${response.statusText}`;
    throw new AdminApiError(response.status, message);
  }
  return body as T;
}

export async function adminFetchText(
  config: AdminConfig,
  path: string,
  signal?: AbortSignal,
): Promise<string> {
  const response = await fetch(adminUrl(config, path), {
    headers: adminHeaders(config),
    signal,
  });
  const text = await response.text();
  if (!response.ok) {
    let message = text;
    if (text) {
      try {
        const parsed = JSON.parse(text) as { error?: unknown };
        if (parsed && typeof parsed === "object" && "error" in parsed) {
          message = String(parsed.error);
        }
      } catch {
        // plain-text error body
      }
    }
    throw new AdminApiError(
      response.status,
      message || `${response.status} ${response.statusText}`,
    );
  }
  return text;
}

export function getAdminStatus(config: AdminConfig, signal?: AbortSignal) {
  return adminFetch<AdminStatus>(config, "/admin/status", { signal });
}

export function getAdminAudit(config: AdminConfig, limit = 100, signal?: AbortSignal) {
  return adminFetch<AdminAuditResponse>(
    config,
    `/admin/audit?limit=${encodeURIComponent(String(limit))}`,
    { signal },
  );
}

export function getAdminMetrics(config: AdminConfig, signal?: AbortSignal) {
  return adminFetchText(config, "/admin/metrics", signal);
}

export function getAdminHosts(config: AdminConfig, signal?: AbortSignal) {
  return adminFetch<{ hosts: AdminHost[] }>(config, "/admin/hosts", { signal });
}

export function addAdminHost(config: AdminConfig, payload: Record<string, unknown>) {
  return adminFetch<AdminHost>(config, "/admin/hosts", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
}

export function deleteAdminHost(config: AdminConfig, id: string) {
  return adminFetch<{ ok?: boolean }>(
    config,
    `/admin/hosts/${encodeURIComponent(id)}`,
    { method: "DELETE" },
  );
}

export function getAdminGateways(config: AdminConfig, signal?: AbortSignal) {
  return adminFetch<{ gateways: AdminGateway[] }>(config, "/admin/gateways", { signal });
}

export function getAdminGateway(config: AdminConfig, id: string, signal?: AbortSignal) {
  return adminFetch<AdminGateway>(
    config,
    `/admin/gateways/${encodeURIComponent(id)}`,
    { signal },
  );
}

export function upsertAdminGateway(
  config: AdminConfig,
  payload: Record<string, unknown>,
  updateId?: string,
) {
  const path = updateId
    ? `/admin/gateways/${encodeURIComponent(updateId)}`
    : "/admin/gateways";
  return adminFetch<AdminGateway>(config, path, {
    method: updateId ? "PUT" : "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
}

export function restartAdminGateway(config: AdminConfig, id: string) {
  return adminFetch<AdminGateway>(
    config,
    `/admin/gateways/${encodeURIComponent(id)}/restart`,
    { method: "POST" },
  );
}

export function deleteAdminGateway(config: AdminConfig, id: string, force: boolean) {
  return adminFetch<{ ok?: boolean }>(
    config,
    `/admin/gateways/${encodeURIComponent(id)}?force=${force ? "true" : "false"}`,
    { method: "DELETE" },
  );
}

export function getAdminAccounts(config: AdminConfig, signal?: AbortSignal) {
  return adminFetch<AdminAccountsResponse>(config, "/admin/accounts", { signal });
}

export function addAdminAccount(config: AdminConfig, payload: Record<string, unknown>) {
  return adminFetch<Record<string, unknown>>(config, "/admin/accounts", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
}

export function deleteAdminAccount(config: AdminConfig, id: string, force: boolean) {
  return adminFetch<{ ok?: boolean }>(
    config,
    `/admin/accounts/${encodeURIComponent(id)}?force=${force ? "true" : "false"}`,
    { method: "DELETE" },
  );
}

export function setAdminSharedMd(config: AdminConfig, gateway: string) {
  return adminFetch<Record<string, unknown>>(config, "/admin/market-data", {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ gateway }),
  });
}

export function getAdminArchiveStatus(config: AdminConfig, signal?: AbortSignal) {
  return adminFetch<ArchiveStatusResponse>(config, "/admin/archive/status", { signal });
}

export function backupAdminArchive(config: AdminConfig, keep?: number) {
  const suffix = keep !== undefined && keep >= 0 ? `?keep=${encodeURIComponent(String(keep))}` : "";
  return adminFetch<{
    ok?: boolean;
    path?: string;
    files?: number;
    bytes?: number;
    format?: string;
    pruned?: number;
  }>(config, `/admin/archive/backup${suffix}`, { method: "POST" });
}
