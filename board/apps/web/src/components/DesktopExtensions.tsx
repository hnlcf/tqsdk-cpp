import { For, Show, createSignal, onMount } from "solid-js";
import { desktopInvoke, isDesktop } from "../lib/desktop";

interface ExtensionInfo {
  schema: number;
  id: string;
  name: string;
  version: string;
  kind: string;
  entry: string;
  wasm_sha256: string;
  abi_name: string;
  abi_version: number;
  capabilities: string[];
}

export default function DesktopExtensions() {
  const [items, setItems] = createSignal<ExtensionInfo[]>([]);
  const [path, setPath] = createSignal("");
  const [message, setMessage] = createSignal("");
  const [busy, setBusy] = createSignal(false);

  async function refresh() {
    try {
      setItems(await desktopInvoke<ExtensionInfo[]>("list_extensions"));
    } catch (error) {
      setMessage(error instanceof Error ? error.message : String(error));
    }
  }

  onMount(() => {
    if (isDesktop()) void refresh();
  });

  async function install() {
    if (!path().trim()) {
      setMessage("请输入扩展目录路径");
      return;
    }
    setBusy(true);
    try {
      await desktopInvoke("install_extension", { path: path().trim() });
      setMessage("扩展已安装");
      setPath("");
      await refresh();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : String(error));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Show when={isDesktop()}>
      <section class="panel desktop-extensions">
        <div class="panel-heading">
          <div>
            <span class="eyebrow">WASM EXTENSIONS</span>
            <h2>桌面扩展</h2>
          </div>
          <span class="source-badge">SANDBOXED</span>
        </div>
        <p class="desktop-extensions-copy">
          指标/策略扩展通过 Rust wasmtime 沙箱运行，不导入宿主函数，不直接访问网络、文件或交易接口。
        </p>
        <div class="desktop-extension-install">
          <input
            value={path()}
            placeholder="扩展目录，例如 /path/to/ema6"
            onInput={(event) => setPath(event.currentTarget.value)}
          />
          <button type="button" class="ghost-button" disabled={busy()} onClick={() => void install()}>
            {busy() ? "安装中" : "安装目录"}
          </button>
          <button type="button" class="ghost-button" disabled={busy()} onClick={() => void refresh()}>
            刷新
          </button>
        </div>
        <Show when={message()}>
          <div class="desktop-extension-message">{message()}</div>
        </Show>
        <div class="desktop-extension-list">
          <For each={items()}>
            {(item) => (
              <div class="desktop-extension-row">
                <div>
                  <strong>{item.name}</strong>
                  <small>{item.id}@{item.version}</small>
                </div>
                <span class="exchange-tag">{item.kind}</span>
                <span class="mono">{item.abi_name} v{item.abi_version}</span>
                <span class="mono muted">{item.wasm_sha256.slice(0, 12)}…</span>
              </div>
            )}
          </For>
          <Show when={items().length === 0}>
            <div class="empty-state small">暂无已安装扩展</div>
          </Show>
        </div>
      </section>
    </Show>
  );
}
