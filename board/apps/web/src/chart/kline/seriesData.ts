import type { UTCTimestamp } from "lightweight-charts";
import type { OHLCV } from "../../indicators/indicators";
import type { WasmSeries } from "../../indicators/wasm/types";

export function histogramData(bars: OHLCV[], values: Float64Array) {
  const finite = Array.from(values).filter((value) => Number.isFinite(value));
  const maxAbsolute = Math.max(1e-9, ...finite.map((value) => Math.abs(value)));
  return bars.map((bar, index) => {
    const value = values[index];
    if (!Number.isFinite(value)) return { time: bar.time as UTCTimestamp };
    const strength = Math.min(1, Math.abs(value) / maxAbsolute);
    const alpha = (0.35 + strength * 0.65).toFixed(3);
    const color =
      value >= 0 ? `rgba(234, 57, 67, ${alpha})` : `rgba(22, 199, 132, ${alpha})`;
    return { time: bar.time as UTCTimestamp, value, color };
  });
}

export function indicatorValueAt(item: WasmSeries, index: number): number | undefined {
  const value = index >= 0 ? item.values[index] : item.values.at(-1);
  return typeof value === "number" && Number.isFinite(value) ? value : undefined;
}

export function formatIndicatorValue(value: number | undefined): string {
  if (value === undefined) return "—";
  const absolute = Math.abs(value);
  if (absolute >= 1000) return value.toFixed(1);
  if (absolute >= 1) return value.toFixed(2);
  return value.toFixed(4);
}
