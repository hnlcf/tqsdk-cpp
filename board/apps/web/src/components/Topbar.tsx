import { For, Show } from "solid-js";
import type { AccountsResponse } from "../api/client";
import type { Theme, View } from "../lib/storage";

interface Props {
  view: View;
  theme: Theme;
  accounts?: AccountsResponse;
  selectedAccount: string;
  layoutPreset: string;
  layoutPresets: Array<{ value: string; label: string; description: string }>;
  connectionHost: string;
  onConnection: () => void;
  density: "standard" | "compact";
  focusMode: boolean;
  chartGrid: "1x1" | "2x2" | "2x4";
  onLayoutPreset: (preset: string) => void;
  onDensity: () => void;
  onFocus: () => void;
  onGrid: (grid: "1x1" | "2x2" | "2x4") => void;
  onAccount: (account: string) => void;
  onView: (view: View) => void;
  onTheme: () => void;
}

const NAV: Array<{ id: View; label: string }> = [
  { id: "terminal", label: "交易终端" },
  { id: "futures", label: "期货列表" },
  { id: "options", label: "期权链" },
  { id: "ops", label: "运维" },
  { id: "admin", label: "管理" },
];

const GRID_OPTIONS: Array<"1x1" | "2x2" | "2x4"> = ["1x1", "2x2", "2x4"];

export default function Topbar(props: Props) {
  let layoutMenu: HTMLDetailsElement | undefined;

  function closeLayoutMenu() {
    layoutMenu?.removeAttribute("open");
  }

  function chooseLayoutPreset(value: string) {
    props.onLayoutPreset(value);
    closeLayoutMenu();
  }

  return (
    <header class="topbar">
      <span class="brand-mark" title="TQSDK Board">
        TQ
      </span>

      <nav class="main-nav" aria-label="主导航">
        <For each={NAV}>
          {(item) => (
            <button
              type="button"
              class={props.view === item.id ? "active" : ""}
              onClick={() => props.onView(item.id)}
            >
              {item.label}
            </button>
          )}
        </For>
      </nav>

      <button
        type="button"
        class="node-switch"
        title={`当前 node：${props.connectionHost}。点击切换本地/远端节点`}
        onClick={props.onConnection}
      >
        <span class="node-switch-dot" />
        <span class="node-switch-label">节点</span>
        <span class="node-switch-host">{props.connectionHost}</span>
      </button>

      <label class="account-select">
        <small>账户</small>
        <select
          value={props.selectedAccount}
          onChange={(event) => props.onAccount(event.currentTarget.value)}
          aria-label="选择交易账户"
        >
          <For each={props.accounts?.accounts ?? []}>
            {(item) => <option value={item.account_id}>{item.account_id}</option>}
          </For>
        </select>
      </label>

      <div class="topbar-spacer" />

      <details ref={layoutMenu} class="layout-menu">
        <summary class="layout-menu-trigger" aria-label="界面布局选项">
          布局
        </summary>
        <div class="layout-menu-panel">
          <div class="layout-menu-head">
            <strong>界面布局</strong>
            <span>{props.layoutPreset === "custom" ? "自定义" : "预设"}</span>
          </div>

          <label class="layout-menu-row">
            <span>布局模板</span>
            <select
              aria-label="布局模板"
              value={props.layoutPreset}
              onChange={(event) => chooseLayoutPreset(event.currentTarget.value)}
            >
              <Show when={props.layoutPreset === "custom"}>
                <option value="custom" disabled>
                  自定义
                </option>
              </Show>
              <For each={props.layoutPresets}>
                {(preset) => (
                  <option value={preset.value} title={preset.description}>
                    {preset.label}
                  </option>
                )}
              </For>
            </select>
          </label>

          <div class="layout-menu-choices">
            <button
              type="button"
              class={`layout-choice ${props.density === "compact" ? "active" : ""}`}
              aria-label="切换密度"
              aria-pressed={props.density === "compact"}
              onClick={() => {
                props.onDensity();
                closeLayoutMenu();
              }}
            >
              <span>紧凑模式</span>
              <small>{props.density === "compact" ? "已开启" : "标准间距"}</small>
            </button>
            <button
              type="button"
              class={`layout-choice ${props.focusMode ? "active" : ""}`}
              aria-label="切换专注图表"
              aria-pressed={props.focusMode}
              onClick={() => {
                props.onFocus();
                closeLayoutMenu();
              }}
            >
              <span>专注图表</span>
              <small>{props.focusMode ? "已开启" : "隐藏侧栏"}</small>
            </button>
          </div>

          <div class="layout-menu-row layout-menu-grid-row">
            <span>图表网格</span>
            <div class="layout-segment" role="group" aria-label="图表网格">
              <For each={GRID_OPTIONS}>
                {(grid) => (
                  <button
                    type="button"
                    class={props.chartGrid === grid ? "active" : ""}
                    aria-pressed={props.chartGrid === grid}
                    onClick={() => {
                      props.onGrid(grid);
                      closeLayoutMenu();
                    }}
                  >
                    {grid.replace("x", "×")}
                  </button>
                )}
              </For>
            </div>
          </div>
        </div>
      </details>

      <button
        type="button"
        class="theme-toggle"
        onClick={props.onTheme}
        title="切换明暗主题"
      >
        {props.theme === "dark" ? "浅色" : "深色"}
      </button>
    </header>
  );
}
