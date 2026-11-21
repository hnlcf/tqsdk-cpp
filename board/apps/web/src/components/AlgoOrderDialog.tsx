import { For, Show, createEffect, createSignal, onCleanup, onMount } from "solid-js";
import {
  cancelAlgoTask,
  createAlgoTask,
  listAlgoTasks,
  type AlgoName,
  type AlgoStatus,
  type AlgoTaskSnapshot,
  type Quote,
} from "../api/client";
import type { PositionSnapshot } from "../api/client";

interface Props {
  open: boolean;
  symbol: string;
  quote?: Quote;
  position?: PositionSnapshot;
  ready: boolean;
  accountId: string;
  onClose: () => void;
}

const ALGOS: Array<{ value: AlgoName; label: string; note: string }> = [
  {
    value: "ICEBERG",
    label: "冰山下单",
    note: "单档分批，每笔只显示设定手数，成交/撤销后补下一笔。",
  },
  {
    value: "ENHANCED_ICEBERG",
    label: "高效冰山",
    note: "多档并发挂单，逐档向被动方向展开，适合大单拆分。",
  },
  {
    value: "TWAP",
    label: "定时拆单",
    note: "在总时长内按间隔均匀拆单，最后一拍自动补齐剩余量。",
  },
];

const STATUS_LABEL: Record<AlgoStatus, string> = {
  RUNNING: "运行中",
  COMPLETED: "已完成",
  CANCELLED: "已撤销",
  FAILED: "失败",
};

const ALGO_LABEL: Record<AlgoName, string> = {
  ICEBERG: "冰山",
  ENHANCED_ICEBERG: "高效冰山",
  TWAP: "定时拆单",
};

function directionLabel(value: "BUY" | "SELL") {
  return value === "BUY" ? "买" : "卖";
}

export default function AlgoOrderDialog(props: Props) {
  const [algo, setAlgo] = createSignal<AlgoName>("ICEBERG");
  const [direction, setDirection] = createSignal<"BUY" | "SELL">("BUY");
  const [offset, setOffset] = createSignal<"OPEN" | "CLOSE">("OPEN");
  const [volume, setVolume] = createSignal(1);
  const [priceMode, setPriceMode] = createSignal<"ACTIVE" | "PASSIVE">("PASSIVE");
  const [displayVolume, setDisplayVolume] = createSignal(1);
  const [levels, setLevels] = createSignal(2);
  const [durationSec, setDurationSec] = createSignal(300);
  const [intervalSec, setIntervalSec] = createSignal(10);
  const [offsetTicks, setOffsetTicks] = createSignal(0);
  const [busy, setBusy] = createSignal(false);
  const [error, setError] = createSignal("");
  const [result, setResult] = createSignal<AlgoTaskSnapshot>();
  const [tasks, setTasks] = createSignal<AlgoTaskSnapshot[]>([]);
  let pollTimer: number | undefined;

  const closeVolume = () =>
    direction() === "SELL" ? (props.position?.volume_long ?? 0) : (props.position?.volume_short ?? 0);

  async function refreshTasks() {
    try {
      const response = await listAlgoTasks(props.accountId);
      setTasks(response.algos ?? []);
    } catch {
      // 后端版本较旧或网络断开时保持空列表，不阻塞下单弹窗。
      setTasks([]);
    }
  }

  createEffect(() => {
    if (!props.open) {
      if (pollTimer !== undefined) {
        window.clearInterval(pollTimer);
        pollTimer = undefined;
      }
      return;
    }
    setResult(undefined);
    setError("");
    setAlgo("ICEBERG");
    setDirection("BUY");
    setOffset("OPEN");
    setVolume(1);
    setDisplayVolume(1);
    setLevels(2);
    setPriceMode("PASSIVE");
    setDurationSec(300);
    setIntervalSec(10);
    setOffsetTicks(0);
    void refreshTasks();
    if (pollTimer === undefined) {
      pollTimer = window.setInterval(() => void refreshTasks(), 2_000);
    }
  });

  onMount(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape" && props.open && !busy()) props.onClose();
    };
    window.addEventListener("keydown", onKeyDown);
    onCleanup(() => window.removeEventListener("keydown", onKeyDown));
  });

  onCleanup(() => {
    if (pollTimer !== undefined) window.clearInterval(pollTimer);
  });

  function validate() {
    if (!props.ready) return "交易网关未就绪，禁止创建算法任务";
    if (!props.symbol) return "请先选择合约";
    if (!Number.isFinite(volume()) || volume() < 1) return "总手数至少为 1";
    if (!Number.isFinite(displayVolume()) || displayVolume() < 1) return "单笔手数至少为 1";
    if (offset() === "CLOSE") {
      const available = closeVolume();
      if (available <= 0) return direction() === "SELL" ? "没有可平多仓" : "没有可平空仓";
      if (volume() > available) return `可平数量最多 ${available} 手`;
    }
    if (algo() === "TWAP") {
      if (durationSec() < 1) return "总时长至少 1 秒";
      if (intervalSec() < 1) return "间隔至少 1 秒";
      if (intervalSec() > durationSec()) return "间隔不能大于总时长";
      const slices = Math.floor(durationSec() / intervalSec());
      if (slices * displayVolume() < volume()) {
        return "按时长/间隔可拆的量不足，请提高单笔上限或缩短间隔";
      }
    }
    return "";
  }

  async function submit() {
    const reason = validate();
    if (reason) {
      setError(reason);
      return;
    }
    setBusy(true);
    setError("");
    try {
      const response = await createAlgoTask(
        {
          order: {
            instrument_id: props.symbol,
            direction: direction(),
            offset: offset(),
            price_type: "LIMIT",
            limit_price: props.quote?.last_price ?? 0,
            time_cond: "GFD",
            volume_cond: "ANY",
            volume: Math.max(1, Math.floor(volume())),
          },
          algo: algo(),
          price_mode: priceMode(),
          display_volume: Math.max(1, Math.floor(displayVolume())),
          levels: Math.max(1, Math.min(8, Math.floor(levels()))),
          duration_sec: Math.max(1, Math.floor(durationSec())),
          interval_sec: Math.max(1, Math.floor(intervalSec())),
          price_offset_ticks: Number.isFinite(offsetTicks()) ? offsetTicks() : 0,
        },
        props.accountId,
      );
      if (response.error) {
        setError(response.error);
        return;
      }
      if (response.snapshot) setResult(response.snapshot);
      await refreshTasks();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  async function cancel(taskId: string) {
    try {
      await cancelAlgoTask(taskId, props.accountId);
      await refreshTasks();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }

  return (
    <Show when={props.open}>
      <div
        class="algo-scrim"
        onClick={() => {
          if (!busy()) props.onClose();
        }}
      >
        <div
          class="algo-dialog"
          role="dialog"
          aria-modal="true"
          aria-label="算法下单"
          onClick={(event) => event.stopPropagation()}
        >
          <div class="algo-heading">
            <div>
              <span class="eyebrow">ALGORITHM ORDER</span>
              <h3>算法下单</h3>
              <p>真实任务执行；每个子单仍经过风控、预检和网关校验。</p>
            </div>
            <button
              type="button"
              class="icon-button"
              aria-label="关闭算法下单"
              disabled={busy()}
              onClick={props.onClose}
            >
              ×
            </button>
          </div>

          <div class="algo-symbol-line">
            <strong>{props.symbol || "未选择合约"}</strong>
            <span class={`demo-pill ${props.ready ? "live" : ""}`}>
              {props.ready ? "READY" : "LOCKED"}
            </span>
            <span class="muted">
              多 {props.position?.volume_long ?? 0} / 空 {props.position?.volume_short ?? 0}
            </span>
          </div>

          <div class="algo-form">
            <div class="algo-field">
              <span>方向</span>
              <div class="algo-segment">
                <button
                  type="button"
                  class={direction() === "BUY" ? "active buy" : ""}
                  onClick={() => setDirection("BUY")}
                >
                  买入
                </button>
                <button
                  type="button"
                  class={direction() === "SELL" ? "active sell" : ""}
                  onClick={() => setDirection("SELL")}
                >
                  卖出
                </button>
              </div>
            </div>

            <div class="algo-field">
              <span>开平</span>
              <div class="algo-segment">
                <button
                  type="button"
                  class={offset() === "OPEN" ? "active" : ""}
                  onClick={() => setOffset("OPEN")}
                >
                  开仓
                </button>
                <button
                  type="button"
                  class={offset() === "CLOSE" ? "active" : ""}
                  onClick={() => setOffset("CLOSE")}
                >
                  平仓
                </button>
              </div>
            </div>

            <label class="algo-field algo-number">
              <span>总手数</span>
              <input
                aria-label="算法总手数"
                type="number"
                min="1"
                value={volume()}
                onInput={(event) => setVolume(Math.max(1, Number(event.currentTarget.value) || 1))}
              />
            </label>

            <label class="algo-field algo-number">
              <span>价格偏移(跳)</span>
              <input
                aria-label="算法价格偏移"
                type="number"
                step="1"
                value={offsetTicks()}
                onInput={(event) => setOffsetTicks(Number(event.currentTarget.value) || 0)}
              />
            </label>
          </div>

          <div class="algo-picker" role="radiogroup" aria-label="算法类型">
            <For each={ALGOS}>
              {(item) => (
                <button
                  type="button"
                  role="radio"
                  aria-checked={algo() === item.value}
                  class={`algo-option ${algo() === item.value ? "active" : ""}`}
                  onClick={() => setAlgo(item.value)}
                >
                  <strong>{item.label}</strong>
                  <span>{item.note}</span>
                </button>
              )}
            </For>
          </div>

          <div class="algo-form algo-form-detail">
            <div class="algo-field">
              <span>价格方式</span>
              <div class="algo-segment">
                <button
                  type="button"
                  class={priceMode() === "PASSIVE" ? "active" : ""}
                  onClick={() => setPriceMode("PASSIVE")}
                >
                  被动价
                </button>
                <button
                  type="button"
                  class={priceMode() === "ACTIVE" ? "active" : ""}
                  onClick={() => setPriceMode("ACTIVE")}
                >
                  主动价
                </button>
              </div>
            </div>

            <label class="algo-field algo-number">
              <span>{algo() === "TWAP" ? "单笔上限" : "单笔显示量"}</span>
              <input
                aria-label="算法单笔手数"
                type="number"
                min="1"
                value={displayVolume()}
                onInput={(event) =>
                  setDisplayVolume(Math.max(1, Number(event.currentTarget.value) || 1))
                }
              />
            </label>

            <Show when={algo() === "ENHANCED_ICEBERG"}>
              <label class="algo-field algo-number">
                <span>并发档位</span>
                <input
                  aria-label="算法并发档位"
                  type="number"
                  min="1"
                  max="8"
                  value={levels()}
                  onInput={(event) =>
                    setLevels(Math.max(1, Math.min(8, Number(event.currentTarget.value) || 1)))
                  }
                />
              </label>
            </Show>

            <Show when={algo() === "TWAP"}>
              <label class="algo-field algo-number">
                <span>总时长(秒)</span>
                <input
                  aria-label="算法总时长"
                  type="number"
                  min="1"
                  value={durationSec()}
                  onInput={(event) =>
                    setDurationSec(Math.max(1, Number(event.currentTarget.value) || 1))
                  }
                />
              </label>
              <label class="algo-field algo-number">
                <span>拆单间隔(秒)</span>
                <input
                  aria-label="算法拆单间隔"
                  type="number"
                  min="1"
                  value={intervalSec()}
                  onInput={(event) =>
                    setIntervalSec(Math.max(1, Number(event.currentTarget.value) || 1))
                  }
                />
              </label>
            </Show>
          </div>

          <div class="algo-estimate">
            <span>
              预计子单{" "}
              <strong>
                {algo() === "TWAP"
                  ? Math.max(1, Math.ceil(durationSec() / Math.max(1, intervalSec())))
                  : Math.max(1, Math.ceil(volume() / Math.max(1, displayVolume())))}
              </strong>{" "}
              笔
            </span>
            <span>
              每笔 ≤ <strong>{displayVolume()}</strong> 手
            </span>
            <span>
              总量 <strong>{volume()}</strong> 手
            </span>
            <Show
              when={offset() === "CLOSE"}
              fallback={
                <span>
                  开仓 <strong>{volume()}</strong> 手
                </span>
              }
            >
              <span class={closeVolume() < volume() ? "negative" : ""}>
                可平 <strong>{closeVolume()}</strong> 手
              </span>
            </Show>
          </div>

          <Show when={error()}>
            <div class="algo-error">{error()}</div>
          </Show>

          <Show when={result()}>
            {(snapshot) => (
              <div class={`algo-result ${snapshot().status.toLowerCase()}`}>
                <strong>任务 {snapshot().task_id} 已创建</strong>
                <span>
                  {ALGO_LABEL[snapshot().algo]} · {STATUS_LABEL[snapshot().status]} ·{" "}
                  {snapshot().filled_volume}/{snapshot().target_volume} 手
                </span>
                <span>{snapshot().message}</span>
              </div>
            )}
          </Show>

          <div class="algo-actions">
            <button type="button" class="ghost-button" disabled={busy()} onClick={props.onClose}>
              关闭
            </button>
            <button
              type="button"
              class="submit-order buy"
              disabled={busy() || !props.ready}
              onClick={() => void submit()}
            >
              {busy() ? "创建中" : "创建算法任务"}
            </button>
          </div>

          <div class="algo-task-list">
            <div class="algo-task-head">
              <strong>本账户算法任务</strong>
              <button type="button" class="ghost-button" onClick={() => void refreshTasks()}>
                刷新
              </button>
            </div>
            <Show
              when={tasks().length > 0}
              fallback={<div class="algo-task-empty">暂无运行中的算法任务</div>}
            >
              <For each={tasks()}>
                {(task) => (
                  <div class={`algo-task-row ${task.status.toLowerCase()}`}>
                    <span class="algo-task-id">{task.task_id}</span>
                    <span>
                      {ALGO_LABEL[task.algo]} · {directionLabel(task.direction)} ·{" "}
                      {task.offset === "OPEN" ? "开" : "平"} · {task.filled_volume}/
                      {task.target_volume}
                    </span>
                    <span class="algo-task-status">{STATUS_LABEL[task.status]}</span>
                    <Show when={task.status === "RUNNING"}>
                      <button
                        type="button"
                        class="ghost-button"
                        onClick={() => void cancel(task.task_id)}
                      >
                        撤销
                      </button>
                    </Show>
                  </div>
                )}
              </For>
            </Show>
          </div>
        </div>
      </div>
    </Show>
  );
}
