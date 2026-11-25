import {
  ColorType,
  CrosshairMode,
  TickMarkType,
  type IChartApi,
  type ISeriesApi,
  type Time,
} from "lightweight-charts";
import { chartColors, type Theme } from "../theme";
import { chinaDateTime, chinaTickMark } from "../time";

export function createChartOptions(theme: Theme, decimals: number) {
  const colors = chartColors(theme);
  return {
    autoSize: true,
    layout: {
      background: { type: ColorType.Solid, color: colors.background },
      textColor: colors.text,
      fontFamily: "Inter, SFMono-Regular, Menlo, monospace",
      fontSize: 13,
      attributionLogo: true,
    },
    grid: {
      vertLines: { color: colors.grid },
      horzLines: { color: colors.grid },
    },
    crosshair: {
      mode: CrosshairMode.Normal,
      vertLine: { color: colors.crosshair, labelBackgroundColor: colors.crosshairLabel },
      horzLine: { color: colors.crosshair, labelBackgroundColor: colors.crosshairLabel },
    },
    rightPriceScale: {
      borderColor: colors.border,
      scaleMargins: { top: 0.06, bottom: 0.24 },
    },
    timeScale: {
      borderColor: colors.border,
      timeVisible: true,
      secondsVisible: false,
      rightOffset: 8,
      barSpacing: 7,
      tickMarkFormatter: (time: Time, type: TickMarkType) => chinaTickMark(time, type),
    },
    localization: {
      locale: "zh-CN",
      priceFormatter: (price: number) => price.toFixed(decimals),
      timeFormatter: (time: Time) => (typeof time === "number" ? chinaDateTime(time) : ""),
    },
  };
}

export function createCandleOptions(theme: Theme) {
  const colors = chartColors(theme);
  return {
    upColor: colors.up,
    downColor: colors.down,
    borderVisible: true,
    borderUpColor: colors.up,
    borderDownColor: colors.down,
    wickUpColor: colors.up,
    wickDownColor: colors.down,
    priceLineVisible: true,
    lastValueVisible: true,
  };
}

export function createVolumeOptions(theme: Theme) {
  return {
    priceFormat: { type: "volume" as const },
    priceScaleId: "",
    color: chartColors(theme).volumeDown,
    lastValueVisible: false,
    priceLineVisible: false,
  };
}

export function applyChartTheme(
  chart: IChartApi,
  candle: ISeriesApi<"Candlestick">,
  volume: ISeriesApi<"Histogram">,
  theme: Theme,
  decimals: number,
) {
  const colors = chartColors(theme);
  chart.applyOptions({
    layout: {
      background: { type: ColorType.Solid, color: colors.background },
      textColor: colors.text,
    },
    grid: { vertLines: { color: colors.grid }, horzLines: { color: colors.grid } },
    crosshair: {
      mode: CrosshairMode.Normal,
      vertLine: { color: colors.crosshair, labelBackgroundColor: colors.crosshairLabel },
      horzLine: { color: colors.crosshair, labelBackgroundColor: colors.crosshairLabel },
    },
    rightPriceScale: { borderColor: colors.border },
    timeScale: {
      borderColor: colors.border,
      tickMarkFormatter: (time: Time, type: TickMarkType) => chinaTickMark(time, type),
    },
    localization: {
      priceFormatter: (price: number) => price.toFixed(decimals),
      timeFormatter: (time: Time) => (typeof time === "number" ? chinaDateTime(time) : ""),
    },
  });
  candle.applyOptions({
    upColor: colors.up,
    downColor: colors.down,
    borderUpColor: colors.up,
    borderDownColor: colors.down,
    wickUpColor: colors.up,
    wickDownColor: colors.down,
  });
  volume.applyOptions({ color: colors.volumeDown });
}
