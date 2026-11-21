import { For, Show } from "solid-js";
import type { AccountSnapshot, AccountsResponse, ReadyState } from "../api/client";
import type { Theme, View } from "../lib/storage";
import { formatMoney } from "../lib/format";

interface Props {
  view: View;
  theme: Theme;
  streamStatus: "connecting" | "online" | "offline";
  ready?: ReadyState;
  account?: AccountSnapshot;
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
];

export default function Topbar(props: Props) {
  const phase = () => props.ready?.td?.phase ?? "unknown";
  const online = () => props.streamStatus === "online";
  const tradingReady = () => Boolean(props.ready?.ready) && online();

  return (
    <header class="topbar">
      <div class="brand">
        <span class="brand-mark">TQ</span>
        <div>
          <strong>TQSDK Board</strong>
          <small>Futures workstation · REST + WebSocket</small>
        </div>
      </div>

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

      <div class="topbar-meta">
        <span class={`status-dot ${online() ? "live" : "offline"}`} />
        <span>
          {online() ? "行情在线" : props.streamStatus === "connecting" ? "连接中" : "已断开"}
        </span>
        <span class="divider" />
        <span>TD {phase()}</span>
        <Show when={props.ready?.td?.expected_disconnect}>
          <span class="warning-pill">结算预期断线</span>
        </Show>
        <span class="divider" />
        <span class={`source-badge ${tradingReady() ? "live" : ""}`}>
          {tradingReady() ? "LIVE" : "READONLY"}
        </span>
      </div>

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

      <Show when={props.streamStatus !== "online"}>
        <span class="stream-reconnect" role="status" aria-live="polite">
          {props.streamStatus === "connecting" ? "正在连接行情…" : "行情已断开，自动重连中…"}
        </span>
      </Show>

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

      <div class="account-strip">
        <div>
          <small>权益</small>
          <strong>{formatMoney(props.account?.balance)}</strong>
        </div>
        <div>
          <small>可用</small>
          <strong>{formatMoney(props.account?.available)}</strong>
        </div>
        <div>
          <small>保证金</small>
          <strong>{formatMoney(props.account?.margin)}</strong>
        </div>
        <div class={(props.account?.float_profit ?? 0) >= 0 ? "positive" : "negative"}>
          <small>浮动盈亏</small>
          <strong>{formatMoney(props.account?.float_profit)}</strong>
        </div>
      </div>

      <label class="layout-select">
        <span>布局</span>
        <select
          aria-label="布局模板"
          value={props.layoutPreset}
          onChange={(event) => props.onLayoutPreset(event.currentTarget.value)}
        >
          <Show when={props.layoutPreset === "custom"}>
            <option value="custom" disabled>自定义</option>
          </Show>
          <For each={props.layoutPresets}>
            {(preset) => <option value={preset.value} title={preset.description}>{preset.label}</option>}
          </For>
        </select>
      </label>

      <div class="view-controls" aria-label="视图控制">
        <button
          type="button"
          class={`view-toggle ${props.density === "compact" ? "active" : ""}`}
          aria-label="切换密度"
          aria-pressed={props.density === "compact"}
          title={props.density === "compact" ? "切换标准密度" : "切换专业紧凑密度"}
          onClick={props.onDensity}
        >
          {props.density === "compact" ? "标准" : "紧凑"}
        </button>
        <button
          type="button"
          class={`view-toggle ${props.focusMode ? "active" : ""}`}
          aria-label="切换专注图表"
          aria-pressed={props.focusMode}
          title={props.focusMode ? "退出专注图表" : "专注图表，隐藏侧栏和持仓表"}
          onClick={props.onFocus}
        >
          专注
        </button>
        <select
          class="chart-grid-select"
          aria-label="图表网格"
          value={props.chartGrid}
          onChange={(event) =>
            props.onGrid(event.currentTarget.value as "1x1" | "2x2" | "2x4")
          }
          title="图表网格"
        >
          <option value="1x1">1×1</option>
          <option value="2x2">2×2</option>
          <option value="2x4">2×4</option>
        </select>
      </div>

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
