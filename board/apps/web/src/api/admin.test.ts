import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AdminApiError,
  adminFetchText,
  backupAdminArchive,
  clearAdminConfig,
  defaultAdminBase,
  getAdminMetrics,
  getAdminStatus,
  normalizeAdminBase,
  readAdminConfig,
  saveAdminConfig,
  setAdminSharedMd,
} from "./admin";
import { configureApi } from "./http";

function memoryStorage() {
  const values = new Map<string, string>();
  return {
    get length() {
      return values.size;
    },
    clear: () => values.clear(),
    getItem: (key: string) => values.get(key) ?? null,
    key: (index: number) => [...values.keys()][index] ?? null,
    removeItem: (key: string) => {
      values.delete(key);
    },
    setItem: (key: string, value: string) => {
      values.set(key, value);
    },
  };
}

describe("admin client", () => {
  beforeEach(() => {
    vi.stubGlobal("localStorage", memoryStorage());
    configureApi("/api", "");
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    configureApi("/api", "");
  });

  it("normalizes admin bases and derives the loopback admin port", () => {
    expect(normalizeAdminBase("/admin-api/")).toBe("/admin-api");
    expect(normalizeAdminBase("127.0.0.1:18084/")).toBe("http://127.0.0.1:18084");
    expect(normalizeAdminBase("https://node.example.com/admin/")).toBe(
      "https://node.example.com/admin",
    );
    expect(normalizeAdminBase("file:///tmp/admin")).toBeNull();
    expect(normalizeAdminBase("http://user:pass@node:18084")).toBeNull();
    expect(normalizeAdminBase("/")).toBeNull();
    expect(defaultAdminBase()).toBe("/admin-api");
    configureApi("http://10.0.0.8:18081", "");
    expect(defaultAdminBase()).toBe("http://10.0.0.8:18084");
  });

  it("persists and clears admin configuration", () => {
    const initial = readAdminConfig();
    expect(initial.base).toBe("/admin-api");
    expect(initial.token).toBe("");

    const saved = saveAdminConfig("http://127.0.0.1:18084/", " secret-token ");
    expect(saved.base).toBe("http://127.0.0.1:18084");
    expect(saved.token).toBe("secret-token");
    expect(readAdminConfig()).toMatchObject({
      base: "http://127.0.0.1:18084",
      token: "secret-token",
    });

    clearAdminConfig();
    expect(readAdminConfig()).toMatchObject({ base: "/admin-api", token: "" });
  });

  it("sends the admin token and handles JSON/text responses", async () => {
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (url.endsWith("/admin/status")) {
        expect((init?.headers as Record<string, string>)["x-tqsdk-admin-token"]).toBe("tok");
        return new Response(JSON.stringify({ ok: true, accounts: ["default"] }), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        });
      }
      if (url.endsWith("/admin/metrics")) {
        return new Response("tqsdk_node_up 1\n", { status: 200 });
      }
      return new Response(JSON.stringify({ error: "unauthorized" }), {
        status: 401,
        headers: { "Content-Type": "application/json" },
      });
    });
    vi.stubGlobal("fetch", fetchMock);
    const config = { base: "/admin-api", token: "tok" };

    const status = await getAdminStatus(config);
    expect(status.ok).toBe(true);
    expect(fetchMock.mock.calls[0][0]).toBe("/admin-api/admin/status");
    const metrics = await getAdminMetrics(config);
    expect(metrics).toContain("tqsdk_node_up 1");

    await expect(adminFetchText({ base: "/admin-api", token: "bad" }, "/admin/audit")).rejects.toMatchObject({
      name: "AdminApiError",
      status: 401,
      message: "unauthorized",
    });
  });

  it("builds mutation requests for shared MD and archive backup", async () => {
    const calls: Array<{ url: string; init?: RequestInit }> = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init?: RequestInit) => {
        calls.push({ url, init });
        return new Response(JSON.stringify({ ok: true, path: "/tmp/backup" }), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        });
      }),
    );
    const config = { base: "http://127.0.0.1:18084", token: "tok" };
    await setAdminSharedMd(config, "md-tq");
    expect(calls[0].url).toBe("http://127.0.0.1:18084/admin/market-data");
    expect(calls[0].init?.method).toBe("PUT");
    expect(calls[0].init?.body).toBe(JSON.stringify({ gateway: "md-tq" }));

    const backup = await backupAdminArchive(config, 5);
    expect(calls[1].url).toBe("http://127.0.0.1:18084/admin/archive/backup?keep=5");
    expect(calls[1].init?.method).toBe("POST");
    expect(backup.path).toBe("/tmp/backup");
    expect(new AdminApiError(400, "bad")).toMatchObject({ status: 400, message: "bad" });
  });
});
