import { For, Show, createEffect, createSignal, onCleanup } from "solid-js";

export type TradingOperation =
  | { kind: "reverse"; symbol: string; direction: string; total: number }
  | { kind: "roll"; symbol: string; total: number }
  | { kind: "flatten" }
  | { kind: "cancelAll" };

interface Props {
  operation?: TradingOperation;
  onClose: () => void;
  onExecute: (
    operation: TradingOperation,
    roll?: { target: string; volume: number },
  ) => Promise<void>;
}

function operationSymbol(operation?: TradingOperation) {
  return operation && "symbol" in operation ? operation.symbol : "";
}

function operationDirection(operation?: TradingOperation) {
  return operation && "direction" in operation ? operation.direction : "";
}

function operationTotal(operation?: TradingOperation) {
  return operation && "total" in operation ? operation.total : 0;
}

function operationTitle(operation?: TradingOperation) {
  if (!operation) return "";
  if (operation.kind === "reverse") return `反手 ${operation.symbol}`;
  if (operation.kind === "roll") return `移仓 ${operation.symbol}`;
  if (operation.kind === "flatten") return "一键平仓";
  return "全部撤单";
}

/**
 * Confirm/roll dialog kept independent from the table renderer. Keeping the
 * transient form state here means market updates no longer recreate the form
 * values on every table render.
 */
export default function TradingOperationDialog(props: Props) {
  const [busy, setBusy] = createSignal(false);
  const [error, setError] = createSignal("");
  const [target, setTarget] = createSignal("");
  const [volume, setVolume] = createSignal(1);

  createEffect(() => {
    const operation = props.operation;
    if (!operation) return;
    setError("");
    if (operation.kind === "roll") {
      setTarget("");
      setVolume(operation.total);
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape" && !busy()) props.onClose();
    };
    window.addEventListener("keydown", onKeyDown);
    onCleanup(() => window.removeEventListener("keydown", onKeyDown));
  });

  async function execute() {
    const operation = props.operation;
    if (!operation) return;
    setBusy(true);
    setError("");
    try {
      if (operation.kind === "roll") {
        const nextTarget = target().trim();
        if (!nextTarget || nextTarget === operation.symbol) {
          setError("请输入不同的目标合约");
          return;
        }
        const nextVolume = Math.max(0, Math.floor(volume()));
        if (!Number.isFinite(nextVolume)) {
          setError("请输入有效手数");
          return;
        }
        await props.onExecute(operation, { target: nextTarget, volume: nextVolume });
      } else {
        await props.onExecute(operation);
      }
      props.onClose();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Show when={props.operation}>
      {(current) => (
        <div
          class="operation-scrim"
          onClick={() => {
            if (!busy()) props.onClose();
          }}
        >
          <div
            class="operation-dialog"
            role="dialog"
            aria-modal="true"
            aria-label={operationTitle(current())}
            onClick={(event) => event.stopPropagation()}
          >
            <div class="operation-heading">
              <div>
                <span class="eyebrow">TRADING ACTION</span>
                <h3>{operationTitle(current())}</h3>
              </div>
              <button
                type="button"
                class="icon-button"
                aria-label="关闭"
                disabled={busy()}
                onClick={props.onClose}
              >
                ×
              </button>
            </div>

            <Show when={current().kind === "reverse"}>
              <p class="operation-copy">
                将 {operationSymbol(current())} 当前{operationDirection(current())}{" "}
                {operationTotal(current())} 手平仓并反向开仓。
              </p>
            </Show>
            <Show when={current().kind === "roll"}>
              <p class="operation-copy">
                将 {operationSymbol(current())} 的{operationTotal(current())} 手持仓移入目标合约。
              </p>
              <label class="operation-field">
                <span>目标合约</span>
                <input
                  value={target()}
                  placeholder="例如 SHFE.rb2702"
                  onInput={(event) => setTarget(event.currentTarget.value)}
                />
              </label>
              <label class="operation-field">
                <span>移仓手数（0 = 全部）</span>
                <input
                  type="number"
                  min="0"
                  value={volume()}
                  onInput={(event) => setVolume(Number(event.currentTarget.value))}
                />
              </label>
            </Show>
            <Show when={current().kind === "flatten"}>
              <p class="operation-copy">将撤销目标合约的活动委托，并对全部持仓发送平仓单。</p>
            </Show>
            <Show when={current().kind === "cancelAll"}>
              <p class="operation-copy">将撤销当前账户全部活动委托。</p>
            </Show>
            <Show when={error()}>
              <div class="operation-error">{error()}</div>
            </Show>
            <div class="operation-actions">
              <button type="button" class="ghost-button" disabled={busy()} onClick={props.onClose}>
                取消
              </button>
              <button
                type="button"
                class="submit-order buy"
                disabled={busy()}
                onClick={() => void execute()}
              >
                {busy() ? "提交中" : "确认执行"}
              </button>
            </div>
          </div>
        </div>
      )}
    </Show>
  );
}
