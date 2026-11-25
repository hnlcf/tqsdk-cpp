import { Show } from "solid-js";
import type { AccountSnapshot, ReadyState } from "../../api/client";
import { formatMoney } from "../../lib/format";

interface Props {
  streamStatus: "connecting" | "online" | "offline";
  ready?: ReadyState;
  account?: AccountSnapshot;
}

export default function AppFooter(props: Props) {
  const live = () => Boolean(props.ready?.ready) && props.streamStatus === "online";

  return (
    <footer class="footer">
      <div class="footer-status">
        <span class={`status-dot ${props.streamStatus === "online" ? "live" : "offline"}`} />
        <span>
          {props.streamStatus === "online"
            ? "行情在线"
            : props.streamStatus === "connecting"
              ? "连接中"
              : "已断开"}
        </span>
        <Show when={props.streamStatus !== "online"}>
          <span class="stream-reconnect" role="status" aria-live="polite">
            {props.streamStatus === "connecting"
              ? "正在连接行情…"
              : "行情已断开，自动重连中…"}
          </span>
        </Show>
        <span class="footer-divider" />
        <span>TD {props.ready?.td?.phase ?? "unknown"}</span>
        <Show when={props.ready?.td?.expected_disconnect}>
          <span class="warning-pill">结算预期断线</span>
        </Show>
        <span class={`source-badge ${live() ? "live" : ""}`}>
          {live() ? "LIVE" : "READONLY"}
        </span>
      </div>
      <div class="footer-account">
        <span>
          <small>权益</small>
          <strong>{formatMoney(props.account?.balance)}</strong>
        </span>
        <span>
          <small>可用</small>
          <strong>{formatMoney(props.account?.available)}</strong>
        </span>
        <span>
          <small>保证金</small>
          <strong>{formatMoney(props.account?.margin)}</strong>
        </span>
        <span class={(props.account?.float_profit ?? 0) >= 0 ? "positive" : "negative"}>
          <small>浮动盈亏</small>
          <strong>{formatMoney(props.account?.float_profit)}</strong>
        </span>
      </div>
    </footer>
  );
}
