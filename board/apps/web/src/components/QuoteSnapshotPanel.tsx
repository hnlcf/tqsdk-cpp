import { createMemo } from "solid-js";
import type { Quote } from "../api/client";
import { formatPrice, formatVolume, quoteChange, quotePrevious } from "../lib/format";

interface Props {
  quote?: Quote;
  decimals: number;
}

export default function QuoteSnapshotPanel(props: Props) {
  const change = createMemo(() => quoteChange(props.quote));
  const previous = createMemo(() => quotePrevious(props.quote));
  const positive = () => change().change >= 0;

  const cell = (label: string, value: string, tone = "") => (
    <span class={`quote-cell ${tone}`}>
      <small>{label}</small>
      <strong>{value}</strong>
    </span>
  );

  return (
    <section class="panel quote-panel">
      <div class="panel-heading compact">
        <div>
          <span class="eyebrow">MARKET SNAPSHOT</span>
          <h2>行情信息</h2>
        </div>
        <span class="muted">{props.quote?.instrument_name || props.quote?.instrument_id || "—"}</span>
      </div>

      <div class="quote-hero">
        <strong class={positive() ? "positive" : "negative"}>
          {formatPrice(props.quote?.last_price, props.decimals)}
        </strong>
        <span class={positive() ? "positive" : "negative"}>
          {`${change().change >= 0 ? "+" : ""}${change().change.toFixed(props.decimals)}`}
          <em>{`${change().pct >= 0 ? "+" : ""}${change().pct.toFixed(2)}%`}</em>
        </span>
      </div>

      <div class="quote-grid">
        {cell("今开", formatPrice(props.quote?.open, props.decimals))}
        {cell("最高", formatPrice(props.quote?.highest, props.decimals), "positive")}
        {cell("最低", formatPrice(props.quote?.lowest, props.decimals), "negative")}
        {cell("昨结", formatPrice(previous(), props.decimals))}
        {cell("成交量", formatVolume(props.quote?.volume))}
        {cell("持仓量", formatVolume(props.quote?.open_interest))}
        {cell("买一", formatPrice(props.quote?.bid_price1, props.decimals), "positive")}
        {cell("卖一", formatPrice(props.quote?.ask_price1, props.decimals), "negative")}
        {cell("涨停", formatPrice(props.quote?.upper_limit, props.decimals), "positive")}
        {cell("跌停", formatPrice(props.quote?.lower_limit, props.decimals), "negative")}
      </div>
    </section>
  );
}
