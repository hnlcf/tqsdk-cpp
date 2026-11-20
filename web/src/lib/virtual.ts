export interface VirtualWindow {
  start: number;
  end: number;
  paddingTop: number;
  paddingBottom: number;
}

/**
 * Fixed-row windowing for long trading tables.
 *
 * The table keeps real spacer rows, so the scroll thumb covers the full data
 * range while only a bounded number of interactive rows exist in the DOM.
 */
export function virtualWindow(
  total: number,
  scrollTop: number,
  viewportHeight: number,
  rowHeight: number,
  overscan = 6,
): VirtualWindow {
  if (total <= 0 || rowHeight <= 0) {
    return { start: 0, end: 0, paddingTop: 0, paddingBottom: 0 };
  }
  const visible = Math.max(1, Math.ceil(Math.max(0, viewportHeight) / rowHeight));
  const first = Math.max(0, Math.floor(Math.max(0, scrollTop) / rowHeight) - overscan);
  const start = Math.min(total, first);
  const end = Math.min(total, start + visible + overscan * 2);
  return {
    start,
    end,
    paddingTop: start * rowHeight,
    paddingBottom: Math.max(0, total - end) * rowHeight,
  };
}
