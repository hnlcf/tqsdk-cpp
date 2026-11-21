import { createEffect, createSignal, onCleanup } from "solid-js";
import {
  readWorkspaceLayout,
  readWorkspacePreset,
  saveWorkspaceLayout,
  saveWorkspacePreset,
  WORKSPACE_PRESETS,
  type WorkspaceLayout,
  type WorkspacePreset,
} from "../lib/storage";

export type ResizeKind = "watchlist" | "rightRail" | "tradeDesk";

export const LAYOUT_LIMITS = {
  watchlistWidth: { min: 180, max: 420 },
  rightRailWidth: { min: 220, max: 520 },
  tradeDeskHeight: { min: 280, max: 760 },
  rightRailWeight: { min: 0.3 },
} as const;

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, Math.round(value)));
}

/** Pure resize math, separated for unit tests. */
export function applyResize(
  kind: ResizeKind,
  dx: number,
  dy: number,
  start: WorkspaceLayout,
): WorkspaceLayout {
  if (kind === "watchlist") {
    return {
      ...start,
      watchlistWidth: clamp(
        start.watchlistWidth + dx,
        LAYOUT_LIMITS.watchlistWidth.min,
        LAYOUT_LIMITS.watchlistWidth.max,
      ),
    };
  }
  if (kind === "rightRail") {
    return {
      ...start,
      rightRailWidth: clamp(
        start.rightRailWidth - dx,
        LAYOUT_LIMITS.rightRailWidth.min,
        LAYOUT_LIMITS.rightRailWidth.max,
      ),
    };
  }
  return {
    ...start,
    // The drag handle sits on the top edge of the trade desk: dragging upward
    // (negative dy) makes the whole panel taller.
    tradeDeskHeight: clamp(
      start.tradeDeskHeight - dy,
      LAYOUT_LIMITS.tradeDeskHeight.min,
      LAYOUT_LIMITS.tradeDeskHeight.max,
    ),
  };
}

/**
 * Move the separator between two right-rail panels.
 *
 * Weights are stored instead of pixels so the rail stays filled after the
 * window is resized or the trade desk height changes. `containerHeight` only
 * converts the pointer delta into weight space; both neighbours keep at least
 * `LAYOUT_LIMITS.rightRailWeight.min`, so no panel collapses completely.
 */
export function applyRailResize(
  index: number,
  dy: number,
  containerHeight: number,
  start: WorkspaceLayout,
): WorkspaceLayout {
  if (index !== 0 && index !== 1) return start;
  const weights: [number, number, number] = [...start.rightRailWeights];
  const total = weights[0] + weights[1] + weights[2];
  if (!Number.isFinite(total) || total <= 0) return start;
  const delta = (dy / Math.max(1, containerHeight)) * total;
  const pair = weights[index] + weights[index + 1];
  const minimum = Math.min(LAYOUT_LIMITS.rightRailWeight.min, pair / 2);
  let first = weights[index] + delta;
  let second = weights[index + 1] - delta;
  if (first < minimum) {
    first = minimum;
    second = pair - first;
  }
  if (second < minimum) {
    second = minimum;
    first = pair - second;
  }
  weights[index] = Math.round(first * 10_000) / 10_000;
  weights[index + 1] = Math.round(second * 10_000) / 10_000;
  return { ...start, rightRailWeights: weights };
}

/**
 * Resizable workspace state + localStorage persistence.
 *
 * Pointer listeners are installed only while dragging and removed on
 * pointerup/pointercancel or component cleanup.
 */
export function useWorkspaceLayout() {
  const [layout, setLayout] = createSignal<WorkspaceLayout>(readWorkspaceLayout());
  const [preset, setPreset] = createSignal<WorkspacePreset | "custom">(readWorkspacePreset());
  let resize: {
    kind: ResizeKind | "railSection";
    startX: number;
    startY: number;
    startLayout: WorkspaceLayout;
    railIndex?: number;
    railHeight?: number;
  } | null = null;

  const resizeMove = (event: PointerEvent) => {
    if (!resize) return;
    const dx = event.clientX - resize.startX;
    const dy = event.clientY - resize.startY;
    if (resize.kind === "railSection" && resize.railIndex !== undefined) {
      setLayout(
        applyRailResize(
          resize.railIndex,
          dy,
          resize.railHeight ?? 0,
          resize.startLayout,
        ),
      );
      return;
    }
    if (resize.kind === "railSection") return;
    setLayout(applyResize(resize.kind, dx, dy, resize.startLayout));
  };

  const stopResize = () => {
    if (!resize) return;
    resize = null;
    window.removeEventListener("pointermove", resizeMove);
    window.removeEventListener("pointerup", stopResize);
    window.removeEventListener("pointercancel", stopResize);
    saveWorkspaceLayout(layout());
    setPreset("custom");
    saveWorkspacePreset("custom");
  };

  const startResize = (kind: ResizeKind, event: PointerEvent) => {
    event.preventDefault();
    stopResize();
    resize = {
      kind,
      startX: event.clientX,
      startY: event.clientY,
      startLayout: layout(),
    };
    window.addEventListener("pointermove", resizeMove);
    window.addEventListener("pointerup", stopResize);
    window.addEventListener("pointercancel", stopResize);
  };

  /** Drag the separator between right-rail panel `index` and `index + 1`. */
  const startRailResize = (index: number, event: PointerEvent, height: number) => {
    event.preventDefault();
    stopResize();
    resize = {
      kind: "railSection",
      railIndex: index,
      railHeight: height,
      startX: event.clientX,
      startY: event.clientY,
      startLayout: layout(),
    };
    window.addEventListener("pointermove", resizeMove);
    window.addEventListener("pointerup", stopResize);
    window.addEventListener("pointercancel", stopResize);
  };

  function applyPreset(name: WorkspacePreset) {
    const next = WORKSPACE_PRESETS[name];
    setPreset(name);
    setLayout({
      ...next.layout,
      rightRailWeights: [...next.layout.rightRailWeights],
    });
    saveWorkspacePreset(name);
    saveWorkspaceLayout(next.layout);
  }

  createEffect(() => saveWorkspaceLayout(layout()));
  onCleanup(() => {
    window.removeEventListener("pointermove", resizeMove);
    window.removeEventListener("pointerup", stopResize);
    window.removeEventListener("pointercancel", stopResize);
  });

  return {
    layout,
    preset,
    presets: WORKSPACE_PRESETS,
    applyPreset,
    startResize,
    startRailResize,
  };
}
