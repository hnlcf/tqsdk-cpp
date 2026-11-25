import type { JSX } from "solid-js";
import type {
  OptionAnalyticsRow,
  OptionChainItem,
  OptionGreeks,
  Quote,
} from "../../api/client";
import { WING_COLUMN_LABEL, type WingColumn } from "./optionChainLayout";
import { priceOf, type OptionChainRow } from "./optionData";

interface Options {
  selected: () => OptionChainItem[];
  focusedOption: () => OptionChainItem | undefined;
  analyticsBySymbol: () => Map<string, OptionAnalyticsRow>;
  atmStrike: () => number | undefined;
  hoverStrike: () => number | undefined;
  quoteOf: (item?: OptionChainItem) => Quote | undefined;
  onToggle: (item: OptionChainItem) => void;
}

export function createOptionCells(options: Options) {
  function isFocused(item?: OptionChainItem) {
    return !!item && options.focusedOption()?.instrument_id === item.instrument_id;
  }

  function isSelected(item?: OptionChainItem) {
    return !!item && options.selected().some((entry) => entry.instrument_id === item.instrument_id);
  }

  function greekValue(item: OptionChainItem | undefined, key: keyof OptionGreeks): string {
    const value = options.analyticsBySymbol().get(item?.instrument_id ?? "")?.greeks[key];
    if (typeof value !== "number" || !Number.isFinite(value)) return "—";
    return value.toFixed(key === "gamma" ? 3 : 2);
  }

  function selectionCell(item: OptionChainItem | undefined, side: "call" | "put"): JSX.Element {
    return (
      <td data-side={side} class="option-select-cell">
        <input
          type="checkbox"
          aria-label={`选择 ${item?.instrument_id ?? "期权"}`}
          checked={isSelected(item)}
          disabled={!item}
          onChange={() => item && options.onToggle(item)}
        />
      </td>
    );
  }

  function lastPriceText(item?: OptionChainItem) {
    if (!item) return "—";
    const value = priceOf(options.quoteOf(item), item);
    return Number.isFinite(value) && value > 0 ? value.toFixed(2) : "—";
  }

  function volumeOf(item?: OptionChainItem) {
    const value = options.quoteOf(item)?.volume;
    return typeof value === "number" && Number.isFinite(value)
      ? value.toLocaleString("zh-CN")
      : "—";
  }

  function openInterestOf(item?: OptionChainItem) {
    const value = options.quoteOf(item)?.open_interest;
    return typeof value === "number" && Number.isFinite(value)
      ? value.toLocaleString("zh-CN")
      : "—";
  }

  function ivOf(item?: OptionChainItem) {
    const value = options.analyticsBySymbol().get(item?.instrument_id ?? "")?.implied_volatility;
    return typeof value === "number" && Number.isFinite(value)
      ? `${(value * 100).toFixed(1)}%`
      : "—";
  }

  function quoteChange(item?: OptionChainItem) {
    const quote = options.quoteOf(item);
    if (!quote || typeof quote.last_price !== "number") return 0;
    const previous = quote.pre_settlement ?? quote.pre_close;
    if (typeof previous !== "number" || previous <= 0) return 0;
    return quote.last_price - previous;
  }

  function formatChange(item?: OptionChainItem) {
    const change = quoteChange(item);
    return `${change >= 0 ? "+" : ""}${change.toFixed(2)}`;
  }

  function heatStyle(item?: OptionChainItem) {
    const quote = options.quoteOf(item);
    if (!quote || typeof quote.last_price !== "number") return {};
    const previous = quote.pre_settlement ?? quote.pre_close;
    if (typeof previous !== "number" || previous <= 0) return {};
    const pct = ((quote.last_price - previous) / previous) * 100;
    const alpha = Math.min(0.28, Math.max(0.03, Math.abs(pct) / 100));
    return {
      background:
        pct >= 0
          ? `rgba(22, 199, 132, ${alpha.toFixed(3)})`
          : `rgba(234, 57, 67, ${alpha.toFixed(3)})`,
    };
  }

  function wingColumnCell(
    item: OptionChainItem | undefined,
    side: "call" | "put",
    column: WingColumn,
  ): JSX.Element {
    if (column === "select") return selectionCell(item, side);
    const heat = heatStyle(item);
    if (column === "last") {
      return (
        <td
          data-side={side}
          class={`mono option-last-cell ${side === "call" ? "positive" : "negative"}`}
          style={heat}
        >
          {lastPriceText(item)}
        </td>
      );
    }
    if (column === "change") {
      return (
        <td
          data-side={side}
          class={quoteChange(item) >= 0 ? "positive" : "negative"}
          style={heat}
        >
          {formatChange(item)}
        </td>
      );
    }
    if (column === "iv") {
      return (
        <td data-side={side} class="mono" style={heat}>
          {ivOf(item)}
        </td>
      );
    }
    if (column === "volume") {
      return (
        <td data-side={side} class="mono" style={heat}>
          {volumeOf(item)}
        </td>
      );
    }
    if (column === "oi") {
      return (
        <td data-side={side} class="mono" style={heat}>
          {openInterestOf(item)}
        </td>
      );
    }
    return (
      <td
        data-side={side}
        data-greek={column}
        class="mono greek-cell"
        title={WING_COLUMN_LABEL[column]}
        style={heat}
      >
        {greekValue(item, column as keyof OptionGreeks)}
      </td>
    );
  }

  function optionRowClass(row: OptionChainRow) {
    return [
      row.strike === options.atmStrike() ? "option-atm-row" : "",
      isFocused(row.call) || isFocused(row.put) ? "option-focused-row" : "",
      options.hoverStrike() === row.strike ? "option-hover-row" : "",
    ]
      .filter(Boolean)
      .join(" ");
  }

  return { wingColumnCell, optionRowClass };
}
