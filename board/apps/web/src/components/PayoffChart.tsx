import { For, Show, createEffect, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import { formatMoney } from "../lib/format";

export interface PayoffLeg {
  id: string;
  instrumentId: string;
  optionClass: "CALL" | "PUT";
  strike: number;
  premium: number;
  multiplier: number;
  iv: number;
}

interface Props {
  legs: PayoffLeg[];
  spot: number;
  defaultIv: number;
  defaultDays: number;
  resetKey: string;
  onRemove: (id: string) => void;
}

interface Point {
  spot: number;
  expiry: number;
  current: number;
}

const RATE = 0.02;
const SAMPLES = 161;

function clamp(value: number, min: number, max: number) {
  return Math.max(min, Math.min(max, value));
}

function erf(x: number) {
  const sign = x < 0 ? -1 : 1;
  const ax = Math.abs(x);
  const t = 1 / (1 + 0.3275911 * ax);
  const y =
    1 -
    ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t +
      0.254829592) *
      t *
      Math.exp(-ax * ax);
  return sign * y;
}

function normalCdf(x: number) {
  return 0.5 * (1 + erf(x / Math.SQRT2));
}

function intrinsic(type: "CALL" | "PUT", spot: number, strike: number) {
  return type === "CALL" ? Math.max(spot - strike, 0) : Math.max(strike - spot, 0);
}

function blackScholes(
  type: "CALL" | "PUT",
  spot: number,
  strike: number,
  years: number,
  vol: number,
) {
  if (!(spot > 0) || !(strike > 0)) return 0;
  const fallback = intrinsic(type, spot, strike);
  if (!(years > 0) || !(vol > 0)) return fallback;
  const sqrtT = Math.sqrt(years);
  const d1 =
    (Math.log(spot / strike) + (RATE + (vol * vol) / 2) * years) / (vol * sqrtT);
  const d2 = d1 - vol * sqrtT;
  const discountedStrike = strike * Math.exp(-RATE * years);
  const price =
    type === "CALL"
      ? spot * normalCdf(d1) - discountedStrike * normalCdf(d2)
      : discountedStrike * normalCdf(-d2) - spot * normalCdf(-d1);
  // 商品期权多为美式，BS 只作为估值近似；用内在价值做下界。
  return Math.max(price, fallback);
}

function compactMoney(value: number) {
  const abs = Math.abs(value);
  if (abs >= 100_000_000) return `${(value / 100_000_000).toFixed(2)}亿`;
  if (abs >= 10_000) return `${(value / 10_000).toFixed(1)}万`;
  if (abs >= 1_000) return (value / 1_000).toFixed(1);
  return value.toFixed(0);
}

function spotLabel(value: number) {
  if (value >= 1_000) {
    return value.toLocaleString("zh-CN", { maximumFractionDigits: 0 });
  }
  return value.toFixed(2);
}

function fmtSigned(value: number) {
  return `${value >= 0 ? "+" : ""}${formatMoney(value)}`;
}

export default function PayoffChart(props: Props) {
  const [rangePct, setRangePct] = createSignal(12);
  const [ivPct, setIvPct] = createSignal(20);
  const [days, setDays] = createSignal(30);
  const [hover, setHover] = createSignal<{ index: number; x: number; y: number }>();
  const [size, setSize] = createSignal({ width: 360, height: 250 });
  let host: HTMLDivElement | undefined;
  let resetKey = "";
  let ivTouched = false;

  const defaultRange = () => {
    if (!(props.spot > 0) || props.legs.length === 0) return 12;
    const farthest = Math.max(
      ...props.legs.map((leg) => Math.abs(leg.strike / props.spot - 1)),
      0,
    );
    return clamp(Math.ceil(farthest * 100 + 5), 8, 50);
  };

  createEffect(() => {
    const nextKey = props.resetKey;
    if (nextKey === resetKey) return;
    resetKey = nextKey;
    setRangePct(defaultRange());
    setIvPct(clamp((props.defaultIv > 0 ? props.defaultIv : 0.2) * 100, 0.1, 500));
    const days = Number.isFinite(props.defaultDays) ? Math.round(props.defaultDays) : 30;
    setDays(clamp(days, 0, 3_650));
  });

  createEffect(() => {
    // 分析数据晚于选中合约到达时，补上真实 IV 默认值；用户改过就不再覆盖。
    if (!ivTouched && props.defaultIv > 0) {
      setIvPct(clamp(props.defaultIv * 100, 0.1, 500));
    }
  });

  onMount(() => {
    if (!host || typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(() => {
      if (!host) return;
      setSize({
        width: Math.max(240, host.clientWidth),
        height: Math.max(210, host.clientHeight),
      });
    });
    observer.observe(host);
    setSize({
      width: Math.max(240, host.clientWidth),
      height: Math.max(210, host.clientHeight),
    });
    onCleanup(() => observer.disconnect());
  });

  const curve = createMemo(() => {
    const legs = props.legs;
    const spot = props.spot;
    const range = clamp(rangePct(), 1, 100);
    if (!(spot > 0) || legs.length === 0) {
      return {
        points: [] as Point[],
        low: 0,
        high: 0,
        yMin: 0,
        yMax: 0,
        netCost: 0,
        breakevens: [] as number[],
      };
    }
    const low = Math.max(0.0001, spot * (1 - range / 100));
    const high = spot * (1 + range / 100);
    const years = Math.max(0, days()) / 365;
    const vol = clamp(ivPct() / 100, 0.0001, 5);
    const points: Point[] = [];
    for (let index = 0; index <= SAMPLES; index++) {
      const price = low + ((high - low) * index) / SAMPLES;
      let expiry = 0;
      let current = 0;
      for (const leg of legs) {
        const multiplier = leg.multiplier > 0 ? leg.multiplier : 1;
        expiry += (intrinsic(leg.optionClass, price, leg.strike) - leg.premium) * multiplier;
        current +=
          (blackScholes(leg.optionClass, price, leg.strike, years, vol) - leg.premium) *
          multiplier;
      }
      points.push({ spot: price, expiry, current });
    }
    const values = points.flatMap((point) => [point.expiry, point.current]);
    let yMin = Math.min(0, ...values);
    let yMax = Math.max(0, ...values);
    if (yMax === yMin) {
      yMax += 1;
      yMin -= 1;
    }
    const padding = (yMax - yMin) * 0.1;
    yMin -= padding;
    yMax += padding;

    const breakevens: number[] = [];
    for (let index = 1; index < points.length; index++) {
      const previous = points[index - 1];
      const currentPoint = points[index];
      if (previous.expiry === 0) {
        breakevens.push(previous.spot);
        continue;
      }
      if ((previous.expiry < 0 && currentPoint.expiry >= 0) ||
          (previous.expiry > 0 && currentPoint.expiry <= 0)) {
        const ratio =
          Math.abs(previous.expiry) /
          Math.max(1e-9, Math.abs(previous.expiry) + Math.abs(currentPoint.expiry));
        breakevens.push(previous.spot + (currentPoint.spot - previous.spot) * ratio);
      }
      if (breakevens.length >= 6) break;
    }
    return {
      points,
      low,
      high,
      yMin,
      yMax,
      netCost: legs.reduce(
        (sum, leg) => sum + leg.premium * (leg.multiplier > 0 ? leg.multiplier : 1),
        0,
      ),
      breakevens,
    };
  });

  const geometry = createMemo(() => {
    const { width, height } = size();
    const margin = { left: 52, right: 12, top: 14, bottom: 25 };
    return {
      margin,
      width,
      height,
      plotWidth: Math.max(1, width - margin.left - margin.right),
      plotHeight: Math.max(1, height - margin.top - margin.bottom),
    };
  });

  const xOf = (spot: number) => {
    const data = curve();
    if (data.high <= data.low) return 0;
    return (
      geometry().margin.left +
      ((spot - data.low) / (data.high - data.low)) * geometry().plotWidth
    );
  };

  const yOf = (value: number) => {
    const data = curve();
    return (
      geometry().margin.top +
      ((data.yMax - value) / Math.max(1e-9, data.yMax - data.yMin)) *
        geometry().plotHeight
    );
  };

  const pathOf = (key: "expiry" | "current") =>
    curve()
      .points.map((point, index) => {
        return `${index === 0 ? "M" : "L"} ${xOf(point.spot).toFixed(2)} ${yOf(
          point[key],
        ).toFixed(2)}`;
      })
      .join(" ");

  const areaPath = () => {
    const data = curve();
    if (data.points.length === 0) return "";
    const baseline = yOf(0).toFixed(2);
    return `${pathOf("expiry")} L ${xOf(data.high).toFixed(2)} ${baseline} L ${xOf(
      data.low,
    ).toFixed(2)} ${baseline} Z`;
  };

  const xTicks = createMemo(() => {
    const data = curve();
    if (data.points.length === 0) return [] as number[];
    const count = Math.max(4, Math.min(7, Math.floor(geometry().plotWidth / 78)));
    return Array.from({ length: count }, (_, index) => {
      return data.low + ((data.high - data.low) * index) / (count - 1);
    });
  });

  const yTicks = createMemo(() => {
    const data = curve();
    if (data.points.length === 0) return [] as number[];
    return Array.from({ length: 5 }, (_, index) => {
      return data.yMin + ((data.yMax - data.yMin) * index) / 4;
    });
  });

  function onPointerMove(event: PointerEvent & { currentTarget: SVGRectElement }) {
    const data = curve();
    if (data.points.length === 0) return;
    const rect = event.currentTarget.ownerSVGElement?.getBoundingClientRect();
    if (!rect) return;
    const x = event.clientX - rect.left;
    const plotStart = geometry().margin.left;
    const plotEnd = geometry().margin.left + geometry().plotWidth;
    if (x < plotStart || x > plotEnd) {
      setHover(undefined);
      return;
    }
    const ratio = (x - plotStart) / geometry().plotWidth;
    const index = clamp(Math.round(ratio * SAMPLES), 0, data.points.length - 1);
    const point = data.points[index];
    setHover({ index, x: xOf(point.spot), y: yOf(point.expiry) });
  }

  const hoverPoint = () => {
    const current = hover();
    if (!current) return undefined;
    return curve().points[current.index];
  };

  const tooltipX = () => {
    const current = hover();
    if (!current) return 0;
    return current.x + 158 > geometry().width - 8
      ? Math.max(8, current.x - 166)
      : current.x + 10;
  };

  const tooltipY = () => {
    const current = hover();
    if (!current) return 0;
    return clamp(current.y - 54, 6, geometry().height - 76);
  };

  return (
    <div class="payoff-chart payoff-pro">
      <div class="payoff-controls">
        <label>
          <span>波动范围 ±%</span>
          <input
            aria-label="波动范围"
            type="number"
            min="1"
            max="100"
            step="1"
            value={rangePct()}
            onInput={(event) => {
              const value = Number(event.currentTarget.value);
              if (Number.isFinite(value) && value > 0) setRangePct(clamp(value, 1, 100));
            }}
          />
        </label>
        <label>
          <span>IV %</span>
          <input
            aria-label="IV"
            type="number"
            min="0.1"
            max="500"
            step="0.1"
            value={ivPct().toFixed(1)}
            onInput={(event) => {
              const value = Number(event.currentTarget.value);
              if (Number.isFinite(value) && value > 0) {
                ivTouched = true;
                setIvPct(clamp(value, 0.1, 500));
              }
            }}
          />
        </label>
        <label>
          <span>剩余到期(天)</span>
          <input
            aria-label="剩余到期天数"
            type="number"
            min="0"
            max="3650"
            step="1"
            value={days()}
            onInput={(event) => {
              const value = Number(event.currentTarget.value);
              if (Number.isFinite(value) && value >= 0) setDays(clamp(value, 0, 3_650));
            }}
          />
        </label>
      </div>

      <div class="payoff-summary">
        <span>
          净权利金 <strong>{formatMoney(curve().netCost)}</strong>
        </span>
        <span>
          盈亏平衡{" "}
          <strong>
            {curve().breakevens.length > 0
              ? curve()
                  .breakevens.map((value) => spotLabel(value))
                  .join(" / ")
              : "—"}
          </strong>
        </span>
        <span class="payoff-summary-note">
          实际 IV {(props.defaultIv * 100).toFixed(1)}% · 参考 {Math.round(props.defaultDays)} 天
        </span>
      </div>

      <div class="payoff-chart-canvas" ref={host}>
        <Show
          when={curve().points.length > 0}
          fallback={<div class="empty-state small">勾选期权后生成收益曲线</div>}
        >
          <svg
            width={geometry().width}
            height={geometry().height}
            role="img"
            aria-label="组合到期收益曲线"
          >
            <For each={yTicks()}>
              {(tick) => (
                <>
                  <line
                    x1={geometry().margin.left}
                    x2={geometry().width - geometry().margin.right}
                    y1={yOf(tick)}
                    y2={yOf(tick)}
                    class="payoff-grid"
                  />
                  <text
                    x={geometry().margin.left - 6}
                    y={yOf(tick) + 3}
                    class="payoff-axis-text payoff-axis-y"
                  >
                    {compactMoney(tick)}
                  </text>
                </>
              )}
            </For>
            <For each={xTicks()}>
              {(tick) => (
                <>
                  <line
                    x1={xOf(tick)}
                    x2={xOf(tick)}
                    y1={geometry().margin.top}
                    y2={geometry().height - geometry().margin.bottom}
                    class="payoff-grid payoff-grid-vertical"
                  />
                  <text
                    x={xOf(tick)}
                    y={geometry().height - 8}
                    class="payoff-axis-text payoff-axis-x"
                  >
                    {spotLabel(tick)}
                  </text>
                </>
              )}
            </For>
            <line
              x1={geometry().margin.left}
              x2={geometry().width - geometry().margin.right}
              y1={yOf(0)}
              y2={yOf(0)}
              class="axis-zero"
            />
            <text
              x={geometry().width - geometry().margin.right - 2}
              y={yOf(0) - 4}
              class="payoff-zero-label"
              text-anchor="end"
            >
              盈亏 0
            </text>
            <line
              x1={xOf(props.spot)}
              x2={xOf(props.spot)}
              y1={geometry().margin.top}
              y2={geometry().height - geometry().margin.bottom}
              class="payoff-spot-line"
            />
            <text
              x={xOf(props.spot) + 4}
              y={geometry().margin.top + 10}
              class="payoff-spot-label"
            >
              现价 {spotLabel(props.spot)}
            </text>
            <path d={areaPath()} class="payoff-area" />
            <path d={pathOf("expiry")} class="payoff-line expiry" />
            <path d={pathOf("current")} class="payoff-line current" />
            <For each={curve().breakevens.slice(0, 6)}>
              {(value) => (
                <>
                  <circle cx={xOf(value)} cy={yOf(0)} r="3.2" class="payoff-breakeven-dot" />
                  <text
                    x={xOf(value)}
                    y={yOf(0) - 7}
                    class="payoff-breakeven-label"
                    text-anchor="middle"
                  >
                    {spotLabel(value)}
                  </text>
                </>
              )}
            </For>
            <rect
              x={geometry().margin.left}
              y={geometry().margin.top}
              width={geometry().plotWidth}
              height={geometry().plotHeight}
              class="payoff-hit"
              onPointerMove={onPointerMove}
              onPointerLeave={() => setHover(undefined)}
            />
            <Show when={hover()}>
              {(current) => (
                <>
                  <line
                    x1={current().x}
                    x2={current().x}
                    y1={geometry().margin.top}
                    y2={geometry().height - geometry().margin.bottom}
                    class="payoff-crosshair"
                  />
                  <line
                    x1={geometry().margin.left}
                    x2={geometry().width - geometry().margin.right}
                    y1={current().y}
                    y2={current().y}
                    class="payoff-crosshair"
                  />
                  <circle cx={current().x} cy={current().y} r="3.4" class="payoff-hover-dot" />
                  <Show when={hoverPoint()}>
                    {(point) => (
                      <>
                        <circle
                          cx={current().x}
                          cy={yOf(point().current)}
                          r="2.6"
                          class="payoff-hover-dot current"
                        />
                        <g transform={`translate(${tooltipX()}, ${tooltipY()})`}>
                          <rect width="156" height="70" rx="2" class="payoff-tooltip-bg" />
                          <text x="8" y="16" class="payoff-tooltip-text">
                            标的 {spotLabel(point().spot)}
                          </text>
                          <text x="8" y="34" class="payoff-tooltip-text">
                            到期盈亏 {fmtSigned(point().expiry)}
                          </text>
                          <text x="8" y="52" class="payoff-tooltip-text muted">
                            T+{days()}d 估值 {fmtSigned(point().current)}
                          </text>
                          <text x="8" y="66" class="payoff-tooltip-text muted">
                            IV {(ivPct()).toFixed(1)}%
                          </text>
                        </g>
                      </>
                    )}
                  </Show>
                </>
              )}
            </Show>
          </svg>
        </Show>
      </div>

      <div class="payoff-legend-row">
        <span class="payoff-curve-key expiry">到期损益</span>
        <span class="payoff-curve-key current">T+{days()}d 估值</span>
        <span class="payoff-legend-hint">悬停查看十字光标数据</span>
      </div>

      <div class="payoff-legend">
        <For each={props.legs}>
          {(leg) => (
            <button type="button" onClick={() => props.onRemove(leg.id)} title="点击移除">
              {leg.instrumentId} ×
            </button>
          )}
        </For>
      </div>
    </div>
  );
}
