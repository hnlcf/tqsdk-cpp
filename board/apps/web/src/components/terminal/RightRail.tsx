import type { Quote } from "../../api/client";
import OrderBookPanel from "../OrderBookPanel";
import QuoteSnapshotPanel from "../QuoteSnapshotPanel";
import TradeTapePanel, { type TapeRow } from "../TradeTapePanel";

interface Props {
  quote?: Quote;
  decimals: number;
  tape: TapeRow[];
  weights: readonly [number, number, number];
  onPrice: (price: number, side: "BUY" | "SELL") => void;
  onResize: (index: number, event: PointerEvent, railHeight: number) => void;
}

export default function RightRail(props: Props) {
  let rail: HTMLDivElement | undefined;

  return (
    <div
      class="right-rail"
      ref={rail}
      style={
        `--rail-quote-weight:${props.weights[0]};` +
        `--rail-tape-weight:${props.weights[1]};` +
        `--rail-depth-weight:${props.weights[2]}`
      }
    >
      <QuoteSnapshotPanel quote={props.quote} decimals={props.decimals} />
      <div
        class="panel-resizer horizontal rail-resizer"
        title="拖动调整行情信息高度"
        onPointerDown={(event) => props.onResize(0, event, rail?.clientHeight ?? 0)}
      />
      <TradeTapePanel rows={props.tape} decimals={props.decimals} />
      <div
        class="panel-resizer horizontal rail-resizer"
        title="拖动调整分笔成交高度"
        onPointerDown={(event) => props.onResize(1, event, rail?.clientHeight ?? 0)}
      />
      <OrderBookPanel quote={props.quote} decimals={props.decimals} onPrice={props.onPrice} />
    </div>
  );
}
