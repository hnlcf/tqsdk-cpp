import { Show, createEffect, createSignal } from "solid-js";
import {
  clearSavedEndpoint,
  currentConnection,
  normalizeApiBase,
  readSavedEndpoint,
  saveRemoteEndpoint,
} from "../lib/connection";
import {
  isDesktop,
  probeNodeEndpoint,
  registerDesktopEndpoint,
  restartDesktopRuntime,
  saveDesktopConnection,
} from "../lib/desktop";

interface Props {
  open: boolean;
  onClose: () => void;
}

/**
 * Runtime node selector. In a browser the endpoint is applied directly; in the
 * Tauri shell REST is routed through the Rust bridge and WebSocket stays direct.
 * Saving reloads the page so every resource and WS subscription is rebuilt with
 * the new endpoint instead of mixing data from two nodes.
 */
export default function ConnectionSettings(props: Props) {
  const saved = readSavedEndpoint();
  const [mode, setMode] = createSignal<"auto" | "remote">(saved ? "remote" : "auto");
  const [endpoint, setEndpoint] = createSignal(saved?.apiBase ?? "");
  const [token, setToken] = createSignal(saved?.token ?? "");
  const [status, setStatus] = createSignal("");
  const [probeStatus, setProbeStatus] = createSignal<"idle" | "ok" | "error">("idle");
  const [busy, setBusy] = createSignal(false);
  const connection = currentConnection();

  createEffect(() => {
    if (!props.open) return;
    const active = readSavedEndpoint();
    setMode(active ? "remote" : "auto");
    setEndpoint(active?.apiBase ?? "");
    setToken(active?.token ?? "");
    setStatus("");
    setProbeStatus("idle");
  });

  const close = () => {
    if (!busy()) props.onClose();
  };

  const normalizedEndpoint = () => (mode() === "remote" ? normalizeApiBase(endpoint()) : null);

  const probe = async () => {
    const base = normalizedEndpoint();
    if (!base) {
      setProbeStatus("error");
      setStatus("请输入有效的 http(s) node 地址");
      return;
    }
    setBusy(true);
    setProbeStatus("idle");
    setStatus("正在检测…");
    try {
      const result = await probeNodeEndpoint(base, token());
      if (result.status === 200) {
        setProbeStatus("ok");
        setStatus(`节点可达：HTTP ${result.status}`);
      } else {
        setProbeStatus("error");
        setStatus(`节点返回 HTTP ${result.status}`);
      }
    } catch (error) {
      setProbeStatus("error");
      setStatus(error instanceof Error ? error.message : String(error));
    } finally {
      setBusy(false);
    }
  };

  const save = async () => {
    setBusy(true);
    try {
      if (mode() === "auto") {
        clearSavedEndpoint();
        if (isDesktop()) {
          await saveDesktopConnection("auto");
          await restartDesktopRuntime();
        }
      } else {
        const normalized = normalizeApiBase(endpoint());
        if (!normalized) throw new Error("请输入有效的 http(s) node 地址");
        saveRemoteEndpoint(normalized, token());
        if (isDesktop()) {
          await saveDesktopConnection("remote", normalized, token());
          await restartDesktopRuntime();
        } else {
          await registerDesktopEndpoint(normalized).catch(() => {});
        }
      }
      window.location.reload();
    } catch (error) {
      setProbeStatus("error");
      setStatus(error instanceof Error ? error.message : String(error));
      setBusy(false);
    }
  };

  return (
    <Show when={props.open}>
      <div
        class="connection-backdrop"
        role="presentation"
        onMouseDown={(event) => {
          if (event.target === event.currentTarget) close();
        }}
      >
        <section
          class="connection-dialog"
          role="dialog"
          aria-modal="true"
          aria-label="node 连接设置"
          onKeyDown={(event) => {
            if (event.key === "Escape") close();
          }}
        >
          <header class="connection-head">
            <div>
              <span class="eyebrow">CONNECTION</span>
              <h2>node 连接</h2>
            </div>
            <button type="button" class="ghost-button" onClick={close} aria-label="关闭">
              关闭
            </button>
          </header>

          <div class="connection-current">
            <span class={`status-dot ${connection.remote ? "live" : ""}`} />
            <div>
              <strong>{connection.host}</strong>
              <small>
                {connection.pinned
                  ? "本浏览器已固定远端节点"
                  : isDesktop()
                    ? "跟随桌面启动配置"
                    : "同源 /api 代理"}
                {connection.tokenConfigured ? " · 已配置 token" : " · 无 token"}
              </small>
            </div>
          </div>

          <div class="connection-modes" role="radiogroup" aria-label="连接方式">
            <label class={mode() === "auto" ? "active" : ""}>
              <input
                type="radio"
                name="connection-mode"
                checked={mode() === "auto"}
                onChange={() => setMode("auto")}
              />
              <span>
                <strong>自动 / 本地</strong>
                <small>
                  网页端使用同源 `/api`；桌面端由启动器决定本地 sidecar 或
                  `TQSDK_NODE_URL`。
                </small>
              </span>
            </label>
            <label class={mode() === "remote" ? "active" : ""}>
              <input
                type="radio"
                name="connection-mode"
                checked={mode() === "remote"}
                onChange={() => setMode("remote")}
              />
              <span>
                <strong>远端 node</strong>
                <small>直连另一台机器上的 tqsdk-node REST + WebSocket。</small>
              </span>
            </label>
          </div>

          <Show when={mode() === "remote"}>
            <label class="connection-field">
              <span>node 地址</span>
              <input
                type="url"
                inputmode="url"
                placeholder="http://192.168.1.20:18081"
                value={endpoint()}
                onInput={(event) => {
                  setEndpoint(event.currentTarget.value);
                  setProbeStatus("idle");
                }}
                autofocus
              />
            </label>
            <label class="connection-field">
              <span>Bearer token</span>
              <input
                type="password"
                autocomplete="off"
                placeholder="node 开启鉴权时必填"
                value={token()}
                onInput={(event) => {
                  setToken(event.currentTarget.value);
                  setProbeStatus("idle");
                }}
              />
            </label>
            <p class="connection-note">
              远端 node 必须允许本页面 origin（`[serve.auth].allowed_origins`），
              并放行 WebSocket 的 `/stream`。token 只保存在本机站点存储中。
            </p>
          </Show>

          <Show when={status()}>
            <p class={`connection-status ${probeStatus()}`} role="status">
              {status()}
            </p>
          </Show>

          <footer class="connection-foot">
            <Show when={mode() === "remote"}>
              <button type="button" class="ghost-button" disabled={busy()} onClick={probe}>
                检测
              </button>
            </Show>
            <span class="connection-hint">保存后会重载页面并重建行情订阅</span>
            <button type="button" class="ghost-button" disabled={busy()} onClick={close}>
              取消
            </button>
            <button type="button" class="submit-order" disabled={busy()} onClick={save}>
              保存并重载
            </button>
          </footer>
        </section>
      </div>
    </Show>
  );
}
