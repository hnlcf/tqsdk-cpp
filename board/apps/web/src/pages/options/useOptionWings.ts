import { createEffect, createSignal, onCleanup, onMount, type Accessor } from "solid-js";
import type { OptionChainRow } from "./optionData";

interface Options {
  chainRows: Accessor<OptionChainRow[]>;
  atmStrike: Accessor<number | undefined>;
  underlying: Accessor<string>;
  view: Accessor<"chain" | "surface">;
  rowHeight: Accessor<number>;
}

export function useOptionWings(options: Options) {
  const [optionScroll, setOptionScroll] = createSignal({ top: 0, height: 300 });
  const [wingRange, setWingRange] = createSignal(0);
  const [wingShift, setWingShift] = createSignal(0);
  let optionPanel: HTMLDivElement | undefined;
  let callWing: HTMLDivElement | undefined;
  let putWing: HTMLDivElement | undefined;
  let callHeadViewport: HTMLDivElement | undefined;
  let putHeadViewport: HTMLDivElement | undefined;
  let wingObserver: ResizeObserver | undefined;
  let syncingWings = false;
  let centeredChainKey = "";

  function measureWings() {
    const call = callWing;
    const put = putWing;
    if (!call || !put) return;
    const max = Math.max(
      0,
      call.scrollWidth - call.clientWidth,
      put.scrollWidth - put.clientWidth,
    );
    setWingRange(max);
    const shift = Math.min(wingShift(), max);
    setWingShift(shift);
    syncingWings = true;
    call.scrollLeft = max - shift;
    put.scrollLeft = shift;
    if (callHeadViewport) callHeadViewport.scrollLeft = max - shift;
    if (putHeadViewport) putHeadViewport.scrollLeft = shift;
    window.requestAnimationFrame(() => {
      syncingWings = false;
    });
  }

  function applyWingShift(value: number) {
    const max = wingRange();
    const shift = Math.max(0, Math.min(max, Math.round(value)));
    if (callWing) callWing.scrollLeft = max - shift;
    if (putWing) putWing.scrollLeft = shift;
    if (callHeadViewport) callHeadViewport.scrollLeft = max - shift;
    if (putHeadViewport) putHeadViewport.scrollLeft = shift;
    setWingShift(shift);
    syncingWings = true;
    window.requestAnimationFrame(() => {
      syncingWings = false;
    });
  }

  function onWingScroll(
    side: "call" | "put",
    event: Event & { currentTarget: HTMLDivElement },
  ) {
    if (syncingWings) return;
    const shift =
      side === "call"
        ? wingRange() - event.currentTarget.scrollLeft
        : event.currentTarget.scrollLeft;
    applyWingShift(shift);
  }

  function onWingWheel(event: WheelEvent) {
    const horizontal = Math.abs(event.deltaX) > Math.abs(event.deltaY) || event.shiftKey;
    if (horizontal) {
      event.preventDefault();
      const delta = event.deltaX !== 0 ? event.deltaX : event.deltaY;
      applyWingShift(wingShift() + delta);
      return;
    }
    if (optionPanel) {
      event.preventDefault();
      optionPanel.scrollTop += event.deltaY;
      setOptionScroll({
        top: optionPanel.scrollTop,
        height: optionPanel.clientHeight || 300,
      });
    }
  }

  function onOptionScroll(event: Event & { currentTarget: HTMLDivElement }) {
    const target = event.currentTarget;
    setOptionScroll({
      top: target.scrollTop,
      height: target.clientHeight || 300,
    });
  }

  onMount(() => {
    const scheduleMeasure = () => window.requestAnimationFrame(() => measureWings());
    window.addEventListener("resize", scheduleMeasure);
    if (typeof ResizeObserver !== "undefined" && optionPanel) {
      wingObserver = new ResizeObserver(scheduleMeasure);
      if (callWing) wingObserver.observe(callWing);
      if (putWing) wingObserver.observe(putWing);
    }
    scheduleMeasure();
    void document.fonts?.ready.then(scheduleMeasure);
    onCleanup(() => {
      window.removeEventListener("resize", scheduleMeasure);
      wingObserver?.disconnect();
    });
  });

  createEffect(() => {
    // Row count changes alter scrollWidth, so re-measure both wings.
    options.chainRows().length;
    options.view();
    window.requestAnimationFrame(() => measureWings());
  });

  createEffect(() => {
    const rows = options.chainRows();
    const atm = options.atmStrike();
    const currentView = options.view();
    const height = options.rowHeight();
    if (currentView !== "chain" || rows.length === 0 || atm === undefined) return;
    const key = `${options.underlying()}|${rows.length}|${atm}|${height}`;
    if (key === centeredChainKey) return;
    window.requestAnimationFrame(() => {
      const panel = optionPanel;
      if (!panel || panel.clientHeight === 0) return;
      const index = rows.findIndex((row) => row.strike === atm);
      if (index < 0) return;
      const estimated = Math.max(0, index * height - panel.clientHeight / 2);
      panel.scrollTop = estimated;
      setOptionScroll({ top: estimated, height: panel.clientHeight });
      window.requestAnimationFrame(() => {
        const row = callWing?.querySelector(".option-atm-row") as HTMLElement | null;
        if (!row) {
          centeredChainKey = key;
          return;
        }
        const panelRect = panel.getBoundingClientRect();
        const rowRect = row.getBoundingClientRect();
        const top = Math.max(
          0,
          panel.scrollTop + rowRect.top - panelRect.top - panel.clientHeight / 2 +
            rowRect.height / 2,
        );
        panel.scrollTop = top;
        setOptionScroll({ top, height: panel.clientHeight });
        centeredChainKey = key;
      });
    });
  });

  return {
    optionScroll,
    wingRange,
    wingShift,
    measureWings,
    applyWingShift,
    onWingScroll,
    onWingWheel,
    onOptionScroll,
    setOptionPanel: (element: HTMLDivElement) => {
      optionPanel = element;
    },
    setCallWing: (element: HTMLDivElement) => {
      callWing = element;
    },
    setPutWing: (element: HTMLDivElement) => {
      putWing = element;
    },
    setCallHeadViewport: (element: HTMLDivElement) => {
      callHeadViewport = element;
    },
    setPutHeadViewport: (element: HTMLDivElement) => {
      putHeadViewport = element;
    },
  };
}
