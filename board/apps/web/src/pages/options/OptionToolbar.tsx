import { For } from "solid-js";
import type { OptionChain, OptionProduct } from "../../api/client";

interface SelectorProps {
  productsForExchange: OptionProduct[];
  exchanges: string[];
  contracts: OptionProduct[];
  exchange: string;
  product: string;
  underlying: string;
  activeProduct?: OptionProduct;
  onExchange: (value: string) => void;
  onProduct: (value: string) => void;
  onUnderlying: (value: string) => void;
}

export function OptionSelectors(props: SelectorProps) {
  return (
    <div class="option-selectors">
      <label>
        <span>交易所</span>
        <select value={props.exchange} onChange={(event) => props.onExchange(event.currentTarget.value)}>
          <For each={props.exchanges}>{(item) => <option value={item}>{item}</option>}</For>
        </select>
      </label>
      <label>
        <span>品种</span>
        <select value={props.product} onChange={(event) => props.onProduct(event.currentTarget.value)}>
          <For each={[...new Set(props.productsForExchange.map((item) => item.product))]}>
            {(item) => <option value={item}>{item}</option>}
          </For>
        </select>
      </label>
      <label>
        <span>合约</span>
        <select
          value={props.underlying}
          onChange={(event) => props.onUnderlying(event.currentTarget.value)}
        >
          <For each={props.contracts}>
            {(item) => <option value={item.underlying_symbol}>{item.underlying_symbol}</option>}
          </For>
        </select>
      </label>
      <div class="expiry-chip">
        <span>到期</span>
        <strong>
          {props.activeProduct?.expire_datetime
            ? new Date(props.activeProduct.expire_datetime * 1000).toLocaleDateString("zh-CN")
            : "—"}
        </strong>
      </div>
    </div>
  );
}

interface ToolbarProps {
  view: "chain" | "surface";
  model: "european" | "american";
  steps: number;
  chain?: OptionChain;
  atmStrike?: number;
  atmIv?: number;
  status: "loading" | "live" | "mock" | "error";
  loadError: string;
  analyticsError: string;
  onView: (view: "chain" | "surface") => void;
  onModel: (model: "european" | "american") => void;
  onSteps: (steps: number) => void;
}

export function OptionToolbar(props: ToolbarProps) {
  const callPutRatio = () =>
    props.chain
      ? ((props.chain.calls.length / Math.max(1, props.chain.puts.length)) * 100).toFixed(0)
      : "—";
  const totalContracts = () =>
    props.chain
      ? (props.chain.calls.length + props.chain.puts.length).toLocaleString("zh-CN")
      : "—";

  return (
    <div class="option-toolbar">
      <div class="exchange-tabs">
        <button
          type="button"
          class={props.view === "chain" ? "active" : ""}
          onClick={() => props.onView("chain")}
        >
          T型报价
        </button>
        <button
          type="button"
          class={props.view === "surface" ? "active" : ""}
          onClick={() => props.onView("surface")}
        >
          波动率曲面
        </button>
      </div>
      <div class="option-model">
        <label>
          <span>模型</span>
          <select
            value={props.model}
            onChange={(event) =>
              props.onModel(event.currentTarget.value === "american" ? "american" : "european")
            }
          >
            <option value="european">欧式 BS</option>
            <option value="american">美式 CRR</option>
          </select>
        </label>
        <label>
          <span>步数</span>
          <input
            type="number"
            min="10"
            max="1000"
            step="10"
            value={props.steps}
            onInput={(event) =>
              props.onSteps(
                Math.max(10, Math.min(1000, Number(event.currentTarget.value) || 120)),
              )
            }
          />
        </label>
      </div>
      <div class="option-summary">
        <span>
          认沽/认购 <strong>{callPutRatio()}%</strong>
        </span>
        <span>
          平值行权价 <strong>{props.atmStrike ?? "—"}</strong>
        </span>
        <span>
          平值隐波{" "}
          <strong>{props.atmIv !== undefined ? `${(props.atmIv * 100).toFixed(1)}%` : "—"}</strong>
        </span>
        <span>
          总持仓 <strong>{totalContracts()}</strong>
        </span>
      </div>
      <span class={`source-badge ${props.status === "live" ? "live" : ""}`}>
        {props.loadError ||
          props.analyticsError ||
          (props.status === "live" ? "实时行情" : "等待后端")}
      </span>
    </div>
  );
}
