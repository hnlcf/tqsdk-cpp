import { For, Show, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import {
  AdminApiError,
  addAdminAccount,
  addAdminHost,
  backupAdminArchive,
  clearAdminConfig,
  deleteAdminAccount,
  deleteAdminGateway,
  deleteAdminHost,
  getAdminAccounts,
  getAdminArchiveStatus,
  getAdminAudit,
  getAdminGateways,
  getAdminHosts,
  getAdminMetrics,
  getAdminStatus,
  readAdminConfig,
  restartAdminGateway,
  saveAdminConfig,
  setAdminSharedMd,
  upsertAdminGateway,
  type AdminAccount,
  type AdminAuditEntry,
  type AdminConfig,
  type AdminGateway,
  type AdminHost,
  type AdminStatus,
  type ArchiveStatusResponse,
} from "../api/admin";

const TEMPLATE_MD = {
  mode: "managed",
  host: "local",
  spec: {
    id: "md-tq",
    role: "md",
    md_kind: "tq",
    td_kind: "none",
    tq_md: {
      host: "openmd.shinnytech.com",
      port: "443",
      path: "/t/md/front/mobile",
    },
  },
};

const TEMPLATE_SIM_TD = {
  mode: "managed",
  host: "local",
  spec: {
    id: "sim-new-td",
    role: "td",
    md_kind: "none",
    td_kind: "sim",
    sim_td: {
      initial_balance: 1000000.0,
      specs: {
        "SHFE.rb2701": { volume_multiple: 10.0, price_tick: 1.0, margin_rate: 0.1 },
      },
      last_prices: { "SHFE.rb2701": 3800.0 },
    },
  },
};

const TEMPLATE_CTP_TD = {
  mode: "managed",
  host: "local",
  spec: {
    id: "ctp-new-td",
    role: "td",
    md_kind: "none",
    td_kind: "ctp",
    ctp: {
      md_front: "tcp://...",
      td_front: "tcp://...",
      broker_id: "9999",
      user_id: "your_user_id",
      password: "replace-with-ctp-password",
      auth_code: "replace-with-auth-code",
      app_id: "simnow_client_test",
      order_interval_ms: 100,
    },
  },
};

const TEMPLATE_EXTERNAL = {
  mode: "external",
  id: "external-md",
  role: "md",
  endpoint: "tcp://127.0.0.1:14330",
  data_tls: {
    ca_file: "config/tls/ca.pem",
    cert_file: "config/tls/node.pem",
    key_file: "config/tls/node.key",
    server_name: "gateway.internal",
    verify_peer: true,
  },
};

const TEMPLATE_HOST = {
  id: "remote-a",
  url: "https://10.0.0.12:18443",
  token: "replace-with-agent-token",
  agent_tls: {
    ca_file: "config/tls/ca.pem",
    cert_file: "config/tls/node.pem",
    key_file: "config/tls/node.key",
    server_name: "agent-a.internal",
    verify_peer: true,
  },
};

type EditorState = {
  kind: "gateway" | "host";
  title: string;
  text: string;
  updateId?: string;
};

function fmtClock(ms?: number): string {
  if (!ms) return "—";
  return new Date(ms).toLocaleTimeString("zh-CN", { hour12: false });
}

function fmtEndpoint(endpoint: AdminGateway["endpoint"]): string {
  if (!endpoint) return "—";
  if (typeof endpoint === "string") return endpoint;
  if (endpoint.socket) return endpoint.socket;
  if (endpoint.host) {
    return `${endpoint.host}:${endpoint.port ?? ""}${endpoint.tls ? " (TLS)" : ""}`;
  }
  return endpoint.transport ? String(endpoint.transport) : "—";
}

function stateBadgeClass(state?: string): string {
  if (!state) return "admin-badge";
  if (["running", "ready", "external", "ok"].includes(state)) return "admin-badge ok";
  if (["unreachable", "failed", "error", "stopped"].includes(state)) {
    return "admin-badge error";
  }
  return "admin-badge warn";
}

function accountBadgeClass(account: AdminAccount): string {
  if (account.ready) return "admin-badge ok";
  if (account.error) return "admin-badge error";
  return "admin-badge warn";
}

export default function AdminPage() {
  const initial = readAdminConfig();
  const [config, setConfig] = createSignal<AdminConfig>(initial);
  const [baseInput, setBaseInput] = createSignal(initial.base);
  const [tokenInput, setTokenInput] = createSignal(initial.token);
  const [connected, setConnected] = createSignal(initial.token.length > 0);
  const [busy, setBusy] = createSignal(false);
  const [status, setStatus] = createSignal<AdminStatus>();
  const [hosts, setHosts] = createSignal<AdminHost[]>([]);
  const [gateways, setGateways] = createSignal<AdminGateway[]>([]);
  const [accounts, setAccounts] = createSignal<AdminAccount[]>([]);
  const [audit, setAudit] = createSignal<AdminAuditEntry[]>([]);
  const [metrics, setMetrics] = createSignal("");
  const [archive, setArchive] = createSignal<ArchiveStatusResponse>();
  const [backupResult, setBackupResult] = createSignal<{
    path?: string;
    files?: number;
    bytes?: number;
    pruned?: number;
  }>();
  const [error, setError] = createSignal("");
  const [notice, setNotice] = createSignal("");
  const [updatedAt, setUpdatedAt] = createSignal("");
  const [forceDelete, setForceDelete] = createSignal(false);
  const [editor, setEditor] = createSignal<EditorState>();
  const [editorError, setEditorError] = createSignal("");
  const [newAccountId, setNewAccountId] = createSignal("");
  const [newAccountGateway, setNewAccountGateway] = createSignal("");
  const [newAccountLabel, setNewAccountLabel] = createSignal("");

  const mdGateways = createMemo(() =>
    gateways().filter((item) => item.role === "md" || item.role === "both"),
  );
  const tdGateways = createMemo(() =>
    gateways().filter((item) => item.role === "td" || item.role === "both"),
  );
  const configured = () => config().token.trim().length > 0;

  function notify(message: string) {
    setNotice(message);
  }

  function describeError(reason: unknown): string {
    if (reason instanceof AdminApiError) {
      if (reason.status === 401) {
        return "admin token 无效或已轮换（HTTP 401）";
      }
      if (reason.status === 403) {
        return `admin 请求被拒绝（HTTP 403）：${reason.message}`;
      }
      return `admin 请求失败（HTTP ${reason.status}）：${reason.message}`;
    }
    return reason instanceof Error ? reason.message : String(reason);
  }

  async function refresh() {
    if (!configured()) return;
    setBusy(true);
    const cfg = config();
    const results = await Promise.allSettled([
      getAdminStatus(cfg),
      getAdminHosts(cfg),
      getAdminGateways(cfg),
      getAdminAccounts(cfg),
      getAdminAudit(cfg, 100),
      getAdminMetrics(cfg),
      getAdminArchiveStatus(cfg),
    ]);
    const [
      statusResult,
      hostsResult,
      gatewaysResult,
      accountsResult,
      auditResult,
      metricsResult,
      archiveResult,
    ] = results;
    if (statusResult.status === "fulfilled") {
      setStatus(statusResult.value);
      setConnected(true);
    }
    if (hostsResult.status === "fulfilled") setHosts(hostsResult.value.hosts ?? []);
    if (gatewaysResult.status === "fulfilled") setGateways(gatewaysResult.value.gateways ?? []);
    if (accountsResult.status === "fulfilled") {
      setAccounts(accountsResult.value.accounts ?? []);
      if (!newAccountGateway()) {
        const firstTd = gateways().find((item) => item.role === "td" || item.role === "both");
        if (firstTd) setNewAccountGateway(firstTd.id);
      }
    }
    if (auditResult.status === "fulfilled") setAudit(auditResult.value.entries ?? []);
    if (metricsResult.status === "fulfilled") setMetrics(metricsResult.value);
    if (archiveResult.status === "fulfilled") setArchive(archiveResult.value);
    const failures = results.filter(
      (item): item is PromiseRejectedResult => item.status === "rejected",
    );
    if (statusResult.status === "rejected") {
      setConnected(false);
      setError(describeError(statusResult.reason));
    } else if (failures.length > 0) {
      const first = failures[0];
      setError(describeError(first.reason));
    } else {
      setError("");
    }
    setUpdatedAt(new Date().toLocaleTimeString("zh-CN", { hour12: false }));
    setBusy(false);
  }

  async function saveConnection() {
    try {
      const saved = saveAdminConfig(baseInput(), tokenInput());
      setConfig(saved);
      setBaseInput(saved.base);
      setTokenInput(saved.token);
      setError("");
      notify(`已保存 admin 连接：${saved.base}`);
      if (saved.token) await refresh();
      else setConnected(false);
    } catch (failure) {
      setError(describeError(failure));
    }
  }

  async function disconnect() {
    clearAdminConfig();
    const next = readAdminConfig();
    setConfig(next);
    setBaseInput(next.base);
    setTokenInput("");
    setConnected(false);
    setStatus(undefined);
    setHosts([]);
    setGateways([]);
    setAccounts([]);
    setAudit([]);
    setMetrics("");
    setArchive(undefined);
    setError("");
    notify("已清除浏览器中的 admin 连接配置");
  }

  async function runAction(action: () => Promise<unknown>, success: string) {
    try {
      setBusy(true);
      await action();
      setError("");
      notify(success);
      setBusy(false);
      await refresh();
    } catch (failure) {
      setError(describeError(failure));
      setBusy(false);
    }
  }

  function openGatewayEditor(mode: "create" | "edit", gateway?: AdminGateway) {
    if (mode === "edit" && gateway) {
      setEditor({
        kind: "gateway",
        title: `更新网关 ${gateway.id}`,
        text: JSON.stringify(
          {
            mode: gateway.ownership === "managed" ? "managed" : "external",
            host: gateway.host ?? "local",
            spec: { id: gateway.id, role: gateway.role ?? "td" },
          },
          null,
          2,
        ),
        updateId: gateway.id,
      });
    } else {
      setEditor({
        kind: "gateway",
        title: "新建托管网关",
        text: JSON.stringify(TEMPLATE_MD, null, 2),
      });
    }
    setEditorError("");
  }

  function openHostEditor() {
    setEditor({
      kind: "host",
      title: "添加 Host",
      text: JSON.stringify(TEMPLATE_HOST, null, 2),
    });
    setEditorError("");
  }

  function applyTemplate(template: unknown) {
    const current = editor();
    if (!current) return;
    setEditor({ ...current, text: JSON.stringify(template, null, 2) });
    setEditorError("");
  }

  async function submitEditor() {
    const current = editor();
    if (!current) return;
    let payload: Record<string, unknown>;
    try {
      const parsed = JSON.parse(current.text) as unknown;
      if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
        throw new Error("请求体必须是 JSON 对象");
      }
      payload = parsed as Record<string, unknown>;
    } catch (failure) {
      setEditorError(failure instanceof Error ? failure.message : String(failure));
      return;
    }
    try {
      setBusy(true);
      if (current.kind === "gateway") {
        await upsertAdminGateway(config(), payload, current.updateId);
        notify(
          current.updateId
            ? `已更新网关 ${current.updateId}`
            : "已提交新建网关请求",
        );
      } else {
        await addAdminHost(config(), payload);
        notify("已添加 Host");
      }
      setEditor(undefined);
      setEditorError("");
      setBusy(false);
      await refresh();
    } catch (failure) {
      setEditorError(describeError(failure));
      setBusy(false);
    }
  }

  async function addAccount() {
    const id = newAccountId().trim();
    const tdGateway = newAccountGateway().trim();
    if (!id || !tdGateway) {
      setError("账户 id 和 TD 网关必填");
      return;
    }
    const payload: Record<string, unknown> = {
      id,
      td_gateway: tdGateway,
      label: newAccountLabel().trim(),
    };
    await runAction(
      () => addAdminAccount(config(), payload),
      `已添加账户 ${id}`,
    );
    setNewAccountId("");
    setNewAccountLabel("");
  }

  async function applySharedMd(gateway: string) {
    if (!gateway) return;
    await runAction(
      () => setAdminSharedMd(config(), gateway),
      `共享行情网关已切换为 ${gateway}`,
    );
  }

  async function confirmDelete(label: string, action: () => Promise<unknown>) {
    if (!window.confirm(`确认删除 ${label}？此操作会修改 node 注册表。`)) return;
    await runAction(action, `已删除 ${label}`);
  }

  async function archiveBackup() {
    try {
      setBusy(true);
      const result = await backupAdminArchive(config());
      setBackupResult(result);
      notify(`归档备份完成：${result.path ?? ""}`);
      setError("");
      setBusy(false);
      await refresh();
    } catch (failure) {
      setError(describeError(failure));
      setBusy(false);
    }
  }

  onMount(() => {
    if (configured()) void refresh();
    const timer = window.setInterval(() => {
      if (configured() && !busy()) void refresh();
    }, 5000);
    onCleanup(() => window.clearInterval(timer));
  });

  return (
    <main class="admin-page">
      <div class="ops-heading">
        <div>
          <h2>管理控制台</h2>
          <p class="muted">HOSTS / GATEWAYS / ACCOUNTS / AUDIT / ARCHIVE · 每 5 秒刷新</p>
        </div>
        <div class="ops-heading-actions">
          <span class="muted mono">更新 {updatedAt() || "-"}</span>
          <button
            type="button"
            class="ghost-button"
            disabled={busy() || !configured()}
            onClick={() => void refresh()}
          >
            {busy() ? "刷新中…" : "刷新"}
          </button>
        </div>
      </div>

      <Show when={error()}>
        <div class="ops-error" role="alert">
          {error()}
        </div>
      </Show>
      <Show when={notice()}>
        <div class="admin-notice" role="status">
          <span>{notice()}</span>
          <button type="button" class="ghost-button" onClick={() => setNotice("")}>
            关闭
          </button>
        </div>
      </Show>

      <section class="admin-panel admin-connection-panel">
        <div class="admin-panel-head">
          <div>
            <span class="eyebrow">ADMIN CONNECTION</span>
            <h3>Admin API 连接</h3>
          </div>
          <span class={`admin-badge ${connected() ? "ok" : "warn"}`}>
            {connected() ? "已连接" : "未连接"}
          </span>
        </div>
        <div class="admin-connection-grid">
          <label class="admin-field">
            <span>Admin API 地址</span>
            <input
              type="text"
              inputmode="url"
              placeholder="/admin-api 或 http://127.0.0.1:18084"
              value={baseInput()}
              onInput={(event) => setBaseInput(event.currentTarget.value)}
            />
          </label>
          <label class="admin-field">
            <span>Admin Token</span>
            <input
              type="password"
              autocomplete="off"
              placeholder="run/admin.token 的内容"
              value={tokenInput()}
              onInput={(event) => setTokenInput(event.currentTarget.value)}
            />
          </label>
          <div class="admin-connection-actions">
            <button
              type="button"
              class="submit-order"
              disabled={busy()}
              onClick={() => void saveConnection()}
            >
              保存并连接
            </button>
            <button type="button" class="ghost-button" onClick={() => void disconnect()}>
              清除配置
            </button>
          </div>
        </div>
        <p class="admin-hint">
          开发环境默认通过 Vite 的 <code>/admin-api</code> 代理访问
          <code>127.0.0.1:18084</code>；远端 node 可直接填写 admin 地址。Token
          只保存在当前浏览器 localStorage 中，并随请求通过
          <code>x-tqsdk-admin-token</code> 发送。跨域访问需在
          <code>[admin].allowed_origins</code> 中放行当前页面 origin。
        </p>
      </section>

      <Show
        when={configured()}
        fallback={
          <section class="admin-panel admin-empty">
            <strong>尚未配置 Admin Token</strong>
            <p class="muted">
              请先在 node 部署目录读取 <code>run/admin.token</code>（或配置中的
              token），填入上方输入框并保存。未配置时不会发起任何管理请求。
            </p>
          </section>
        }
      >
        <section class="admin-cards">
          <div class="admin-card">
            <small>NODE</small>
            <strong class={status()?.ok ? "positive" : "warning-text"}>
              {status()?.ok ? "ONLINE" : "OFFLINE"}
            </strong>
            <span>controller {status()?.controller_id ?? "—"}</span>
            <span>primary {status()?.primary_account ?? "—"}</span>
            <span>
              hosts {String(status()?.hosts ?? hosts().length)} · gateways{" "}
              {String(status()?.gateways ?? gateways().length)} · accounts{" "}
              {accounts().length}
            </span>
          </div>
          <div class="admin-card">
            <small>SHARED MARKET DATA</small>
            <strong class={status()?.md?.ready ? "positive" : "warning-text"}>
              {status()?.md?.ready ? "READY" : "NOT READY"}
            </strong>
            <span>gateway {status()?.shared_md_gateway || "—"}</span>
            <span>connected {String(Boolean(status()?.md?.connected))}</span>
            <span>error {String(status()?.md?.error ?? "") || "—"}</span>
          </div>
          <div class="admin-card">
            <small>ARCHIVE</small>
            <strong class={archive()?.health?.ok ? "positive" : "warning-text"}>
              {archive()?.health?.ok ? "ONLINE" : "DEGRADED"}
            </strong>
            <span>
              schema {String(archive()?.status?.schema_version ?? "—")} · rows{" "}
              {String(archive()?.status?.kline_rows ?? 0)}
            </span>
            <span>
              tick running {String(Boolean(archive()?.tick?.running))} · symbols{" "}
              {String(archive()?.tick?.symbols ?? 0)}
            </span>
            <span class="mono ops-path">{archive()?.base_url ?? status()?.archive_url ?? "—"}</span>
          </div>
          <div class="admin-card">
            <small>CATALOG</small>
            <strong class={status()?.catalog?.loaded ? "positive" : "warning-text"}>
              {status()?.catalog?.loaded ? "LOADED" : "EMPTY"}
            </strong>
            <span>instruments {String(status()?.catalog?.instruments ?? "—")}</span>
            <span>
              continuous {String(status()?.catalog?.continuous_products ?? "—")} · holidays{" "}
              {String(status()?.catalog?.holidays ?? "—")}
            </span>
            <span class="mono ops-path">
              {String(status()?.catalog?.last_error ?? "") || "ok"}
            </span>
          </div>
        </section>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">MARKET DATA</span>
              <h3>共享行情网关</h3>
            </div>
          </div>
          <div class="admin-inline-form">
            <label class="admin-field">
              <span>当前 shared_md_gateway</span>
              <select
                value={status()?.shared_md_gateway ?? ""}
                onChange={(event) => void applySharedMd(event.currentTarget.value)}
              >
                <For each={mdGateways()}>
                  {(gateway) => (
                    <option value={gateway.id}>
                      {gateway.id} · {gateway.state ?? "unknown"}
                    </option>
                  )}
                </For>
              </select>
            </label>
            <span class="muted">
              所有账户共享同一行情网关；切换会重连共享 MD runtime。
            </span>
          </div>
        </section>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">HOSTS</span>
              <h3>Agent Hosts</h3>
            </div>
            <div class="admin-panel-actions">
              <button type="button" class="ghost-button" onClick={openHostEditor}>
                添加 Host (JSON)
              </button>
            </div>
          </div>
          <div class="admin-table-wrap">
            <table class="admin-table">
              <thead>
                <tr>
                  <th>ID</th>
                  <th>地址</th>
                  <th>Token</th>
                  <th>TLS</th>
                  <th>操作</th>
                </tr>
              </thead>
              <tbody>
                <For each={hosts()}>
                  {(host) => (
                    <tr>
                      <td class="mono strong">{host.id}</td>
                      <td class="mono">{host.socket || host.url || "—"}</td>
                      <td>
                        <span class={`admin-badge ${host.has_token ? "ok" : "warn"}`}>
                          {host.has_token ? "configured" : "missing"}
                        </span>
                      </td>
                      <td>
                        <span class="mono">
                          {host.agent_tls ? "agent TLS" : "—"}
                          {host.gateway_tls ? " · gateway TLS" : ""}
                        </span>
                      </td>
                      <td>
                        <button
                          type="button"
                          class="ghost-button"
                          onClick={() =>
                            void confirmDelete(`host ${host.id}`, () =>
                              deleteAdminHost(config(), host.id),
                            )
                          }
                        >
                          删除
                        </button>
                      </td>
                    </tr>
                  )}
                </For>
              </tbody>
            </table>
            <Show when={hosts().length === 0}>
              <div class="empty-state">暂无 Host</div>
            </Show>
          </div>
        </section>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">GATEWAYS</span>
              <h3>网关</h3>
            </div>
            <div class="admin-panel-actions">
              <label class="admin-force">
                <input
                  type="checkbox"
                  checked={forceDelete()}
                  onChange={(event) => setForceDelete(event.currentTarget.checked)}
                />
                <span>允许 force 删除</span>
              </label>
              <button
                type="button"
                class="ghost-button"
                onClick={() => openGatewayEditor("create")}
              >
                新建网关 (JSON)
              </button>
            </div>
          </div>
          <div class="admin-table-wrap">
            <table class="admin-table">
              <thead>
                <tr>
                  <th>ID</th>
                  <th>角色</th>
                  <th>所有权</th>
                  <th>Host</th>
                  <th>状态</th>
                  <th>Endpoint</th>
                  <th>重启</th>
                  <th>操作</th>
                </tr>
              </thead>
              <tbody>
                <For each={gateways()}>
                  {(gateway) => (
                    <tr>
                      <td class="mono strong">
                        {gateway.id}
                        <Show when={gateway.id === status()?.shared_md_gateway}>
                          <span class="admin-badge ok">SHARED MD</span>
                        </Show>
                      </td>
                      <td class="mono">{gateway.role ?? "—"}</td>
                      <td class="mono">{gateway.ownership ?? "—"}</td>
                      <td class="mono">{gateway.host || "—"}</td>
                      <td>
                        <span class={stateBadgeClass(gateway.state)}>
                          {gateway.state ?? "unknown"}
                        </span>
                        <Show when={gateway.last_error || gateway.message}>
                          <div class="admin-row-error">
                            {gateway.last_error || gateway.message}
                          </div>
                        </Show>
                      </td>
                      <td class="mono admin-endpoint">{fmtEndpoint(gateway.endpoint)}</td>
                      <td class="mono">{gateway.restarts ?? 0}</td>
                      <td class="admin-row-actions">
                        <Show when={(gateway.role === "md" || gateway.role === "both") && gateway.id !== status()?.shared_md_gateway}>
                          <button
                            type="button"
                            class="ghost-button"
                            onClick={() => void applySharedMd(gateway.id)}
                          >
                            设为共享行情
                          </button>
                        </Show>
                        <Show when={gateway.ownership === "managed"}>
                          <button
                            type="button"
                            class="ghost-button"
                            onClick={() =>
                              void runAction(
                                () => restartAdminGateway(config(), gateway.id),
                                `已请求重启网关 ${gateway.id}`,
                              )
                            }
                          >
                            重启
                          </button>
                        </Show>
                        <button
                          type="button"
                          class="ghost-button"
                          onClick={() => openGatewayEditor("edit", gateway)}
                        >
                          更新
                        </button>
                        <button
                          type="button"
                          class="ghost-button danger"
                          onClick={() =>
                            void confirmDelete(`网关 ${gateway.id}`, () =>
                              deleteAdminGateway(config(), gateway.id, forceDelete()),
                            )
                          }
                        >
                          删除
                        </button>
                      </td>
                    </tr>
                  )}
                </For>
              </tbody>
            </table>
            <Show when={gateways().length === 0}>
              <div class="empty-state">暂无网关</div>
            </Show>
          </div>
        </section>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">ACCOUNTS</span>
              <h3>交易账户</h3>
            </div>
          </div>
          <div class="admin-inline-form">
            <label class="admin-field">
              <span>账户 ID</span>
              <input
                type="text"
                placeholder="acct-b"
                value={newAccountId()}
                onInput={(event) => setNewAccountId(event.currentTarget.value)}
              />
            </label>
            <label class="admin-field">
              <span>TD 网关</span>
              <select
                value={newAccountGateway()}
                onChange={(event) => setNewAccountGateway(event.currentTarget.value)}
              >
                <option value="">选择 TD 网关</option>
                <For each={tdGateways()}>
                  {(gateway) => <option value={gateway.id}>{gateway.id}</option>}
                </For>
              </select>
            </label>
            <label class="admin-field">
              <span>标签</span>
              <input
                type="text"
                placeholder="可选"
                value={newAccountLabel()}
                onInput={(event) => setNewAccountLabel(event.currentTarget.value)}
              />
            </label>
            <button
              type="button"
              class="submit-order"
              disabled={busy()}
              onClick={() => void addAccount()}
            >
              添加账户
            </button>
          </div>
          <div class="admin-table-wrap">
            <table class="admin-table">
              <thead>
                <tr>
                  <th>ID</th>
                  <th>标签</th>
                  <th>TD 网关</th>
                  <th>MD 网关</th>
                  <th>Primary</th>
                  <th>Ready</th>
                  <th>Phase</th>
                  <th>操作</th>
                </tr>
              </thead>
              <tbody>
                <For each={accounts()}>
                  {(account) => (
                    <tr>
                      <td class="mono strong">{account.id}</td>
                      <td>{account.label || "—"}</td>
                      <td class="mono">{account.td_gateway ?? "—"}</td>
                      <td class="mono">{account.md_gateway || status()?.shared_md_gateway || "—"}</td>
                      <td>
                        <Show when={account.primary}>
                          <span class="admin-badge ok">PRIMARY</span>
                        </Show>
                      </td>
                      <td>
                        <span class={accountBadgeClass(account)}>
                          {account.ready ? "READY" : "NOT READY"}
                        </span>
                        <Show when={account.error}>
                          <div class="admin-row-error">{account.error}</div>
                        </Show>
                      </td>
                      <td class="mono">
                        {account.phase ?? "—"}
                        <span class="muted">
                          {" "}
                          md {String(Boolean(account.md_ready))} · td{" "}
                          {String(Boolean(account.td_ready))}
                        </span>
                      </td>
                      <td>
                        <button
                          type="button"
                          class="ghost-button danger"
                          onClick={() =>
                            void confirmDelete(`账户 ${account.id}`, () =>
                              deleteAdminAccount(config(), account.id, forceDelete()),
                            )
                          }
                        >
                          删除
                        </button>
                      </td>
                    </tr>
                  )}
                </For>
              </tbody>
            </table>
            <Show when={accounts().length === 0}>
              <div class="empty-state">暂无账户</div>
            </Show>
          </div>
        </section>

        <Show when={editor()}>
          {(current) => (
            <section class="ops-section admin-panel admin-editor">
              <div class="admin-panel-head">
                <div>
                  <span class="eyebrow">JSON REQUEST</span>
                  <h3>{current().title}</h3>
                </div>
                <button
                  type="button"
                  class="ghost-button"
                  onClick={() => setEditor(undefined)}
                >
                  关闭
                </button>
              </div>
              <Show when={current().kind === "gateway"}>
                <div class="admin-template-row">
                  <span class="muted">模板：</span>
                  <button type="button" class="ghost-button" onClick={() => applyTemplate(TEMPLATE_MD)}>
                    TQ MD
                  </button>
                  <button type="button" class="ghost-button" onClick={() => applyTemplate(TEMPLATE_SIM_TD)}>
                    Sim TD
                  </button>
                  <button type="button" class="ghost-button" onClick={() => applyTemplate(TEMPLATE_CTP_TD)}>
                    CTP TD
                  </button>
                  <button
                    type="button"
                    class="ghost-button"
                    onClick={() => applyTemplate(TEMPLATE_EXTERNAL)}
                  >
                    External
                  </button>
                </div>
              </Show>
              <Show when={editorError()}>
                <div class="ops-error">{editorError()}</div>
              </Show>
              <textarea
                class="admin-json-editor"
                spellcheck={false}
                value={current().text}
                onInput={(event) => {
                  const value = event.currentTarget.value;
                  setEditor((state) => (state ? { ...state, text: value } : state));
                }}
              />
              <div class="admin-editor-actions">
                <span class="muted">
                  {current().kind === "gateway"
                    ? "managed gateway 凭据会发送给 agent 并保存在 agent 私有 state_dir；node 注册表不保存密码。"
                    : "Host 请求会先探测 agent /v1/info，失败会返回错误。"}
                </span>
                <button
                  type="button"
                  class="submit-order"
                  disabled={busy()}
                  onClick={() => void submitEditor()}
                >
                  提交 JSON
                </button>
              </div>
            </section>
          )}
        </Show>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">ARCHIVE</span>
              <h3>归档与备份</h3>
            </div>
            <div class="admin-panel-actions">
              <button
                type="button"
                class="ghost-button"
                disabled={busy() || !archive()?.health?.ok}
                onClick={() => void archiveBackup()}
              >
                立即备份
              </button>
            </div>
          </div>
          <div class="admin-kv-grid">
            <span>
              <small>base_url</small>
              <strong class="mono">{archive()?.base_url ?? "—"}</strong>
            </span>
            <span>
              <small>health</small>
              <strong>{archive()?.health?.ok ? "ok" : "unavailable"}</strong>
            </span>
            <span>
              <small>schema / rows</small>
              <strong>
                {String(archive()?.status?.schema_version ?? "—")} /{" "}
                {String(archive()?.status?.kline_rows ?? "—")}
              </strong>
            </span>
            <span>
              <small>tick</small>
              <strong>
                {String(Boolean(archive()?.tick?.enabled))} /{" "}
                {String(Boolean(archive()?.tick?.running))} ·{" "}
                {String(archive()?.tick?.symbols ?? 0)} symbols
              </strong>
            </span>
          </div>
          <Show when={backupResult()}>
            {(result) => (
              <div class="admin-backup-result">
                最近备份：<code>{result().path}</code> · {result().files ?? 0} 个文件 ·{" "}
                {result().bytes ?? 0} bytes
                <Show when={result().pruned}>
                  {" "}
                  · 清理 {result().pruned} 份旧备份
                </Show>
              </div>
            )}
          </Show>
        </section>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">AUDIT</span>
              <h3>最近管理操作</h3>
            </div>
            <span class="muted">{audit().length} 条</span>
          </div>
          <div class="admin-table-wrap admin-audit-wrap">
            <table class="admin-table">
              <thead>
                <tr>
                  <th>时间</th>
                  <th>方法</th>
                  <th>路径</th>
                  <th>状态</th>
                  <th>认证</th>
                </tr>
              </thead>
              <tbody>
                <For each={[...audit()].reverse()}>
                  {(entry) => (
                    <tr>
                      <td class="mono">{fmtClock(entry.ts_ms)}</td>
                      <td class="mono">{entry.method ?? "—"}</td>
                      <td class="mono">{entry.path ?? "—"}</td>
                      <td>
                        <span
                          class={`admin-badge ${
                            (entry.status ?? 0) < 400 ? "ok" : "error"
                          }`}
                        >
                          {entry.status ?? "—"}
                        </span>
                      </td>
                      <td>
                        <span class={`admin-badge ${entry.auth ? "ok" : "error"}`}>
                          {entry.auth ? "ok" : "rejected"}
                        </span>
                      </td>
                    </tr>
                  )}
                </For>
              </tbody>
            </table>
            <Show when={audit().length === 0}>
              <div class="empty-state">暂无审计记录</div>
            </Show>
          </div>
        </section>

        <section class="ops-section admin-panel">
          <div class="admin-panel-head">
            <div>
              <span class="eyebrow">PROMETHEUS</span>
              <h3>Admin Metrics</h3>
            </div>
          </div>
          <pre class="admin-metrics">{metrics() || "暂无指标"}</pre>
        </section>
      </Show>
    </main>
  );
}
