import { For } from "solid-js";
import type { Bar } from "../../data/mock";
import type { Theme } from "../../chart/theme";
import KLineChart from "../../chart/KLineChart";

export interface OptionKlinePeriod {
  id: string;
  label: string;
  duration: number;
}

interface Props {
  periods: readonly OptionKlinePeriod[];
  period: string;
  activeOptionId?: string;
  optionBars: Bar[];
  underlying: string;
  underlyingBars: Bar[];
  theme: Theme;
  onPeriod: (period: string) => void;
}

export default function OptionKlineSection(props: Props) {
  return (
    <section class="option-kline-section">
      <div class="option-kline-toolbar">
        <div>
          <span class="eyebrow">LINKED K-LINE</span>
          <strong>期权 / 标的联动</strong>
        </div>
        <div class="period-tabs option-period-tabs" aria-label="K线周期">
          <For each={props.periods}>
            {(item) => (
              <button
                type="button"
                class={props.period === item.id ? "active" : ""}
                onClick={() => props.onPeriod(item.id)}
              >
                {item.label}
              </button>
            )}
          </For>
        </div>
        <span class="muted">两个图表共用周期</span>
      </div>

      <div class="option-kline-grid">
        <div class="panel selected-chart">
          <div class="panel-heading">
            <div>
              <span class="eyebrow">OPTION K-LINE</span>
              <h2>{props.activeOptionId ?? "选中期权"}</h2>
            </div>
            <span class="muted">{props.period.toUpperCase()}</span>
          </div>
          {props.optionBars.length > 0 ? (
            <div class="mini-chart option-kline-chart">
              <KLineChart
                bars={props.optionBars}
                last={props.optionBars[props.optionBars.length - 1]}
                symbol={props.activeOptionId ?? ""}
                resetKey={`${props.activeOptionId ?? ""}|${props.period}`}
                theme={props.theme}
              />
            </div>
          ) : (
            <div class="empty-state">点击左侧期权合约查看 K 线</div>
          )}
        </div>

        <div class="panel selected-chart">
          <div class="panel-heading">
            <div>
              <span class="eyebrow">UNDERLYING K-LINE</span>
              <h2>{props.underlying || "标的合约"}</h2>
            </div>
            <span class="muted">{props.period.toUpperCase()}</span>
          </div>
          {props.underlyingBars.length > 0 ? (
            <div class="mini-chart option-kline-chart">
              <KLineChart
                bars={props.underlyingBars}
                last={props.underlyingBars[props.underlyingBars.length - 1]}
                symbol={props.underlying}
                resetKey={`${props.underlying}|${props.period}`}
                theme={props.theme}
              />
            </div>
          ) : (
            <div class="empty-state">没有标的 K 线</div>
          )}
        </div>
      </div>
    </section>
  );
}
