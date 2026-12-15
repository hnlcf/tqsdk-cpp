import type { ChartDrawing } from "../chart/drawings";
import { isChartDrawing } from "../chart/drawings";

export type Theme = "dark" | "light";
export type View = "terminal" | "futures" | "options" | "ops" | "admin";

const KEY_THEME = "tqsdk.theme";
const KEY_WATCHLIST = "tqsdk.watchlist.v1";
const KEY_SELECTED = "tqsdk.selected.v1";
const KEY_PERIOD = "tqsdk.period.v1";
const KEY_CHART_MODE = "tqsdk.chartMode.v1";
const KEY_DRAWINGS = "tqsdk.chart.drawings.v1";

export const DEFAULT_WATCHLIST = [
  "SHFE.rb2701",
  "SHFE.ru2701",
  "DCE.m2701",
  "CZCE.SA701",
  "DCE.jm2701",
];

function readJson<T>(key: string, fallback: T): T {
  try {
    const raw = window.localStorage.getItem(key);
    return raw ? (JSON.parse(raw) as T) : fallback;
  } catch {
    return fallback;
  }
}

function writeJson(key: string, value: unknown): void {
  try {
    window.localStorage.setItem(key, JSON.stringify(value));
  } catch {
    // private mode / quota: the current session still works.
  }
}

export function readTheme(): Theme {
  try {
    const query = new URLSearchParams(window.location.search).get("theme");
    if (query === "dark" || query === "light") return query;
    const saved = window.localStorage.getItem(KEY_THEME);
    if (saved === "dark" || saved === "light") return saved;
  } catch {
    // ignore
  }
  return window.matchMedia?.("(prefers-color-scheme: light)").matches ? "light" : "dark";
}

export function saveTheme(theme: Theme): void {
  try {
    window.localStorage.setItem(KEY_THEME, theme);
  } catch {
    // ignore
  }
}

export function readWatchlist(): string[] {
  try {
    const raw = window.localStorage.getItem(KEY_WATCHLIST);
    if (raw !== null) {
      const saved = JSON.parse(raw) as unknown;
      if (Array.isArray(saved)) {
        return [...new Set(saved.filter((item): item is string => typeof item === "string"))];
      }
    }
  } catch {
    // fall through to defaults
  }
  return [...DEFAULT_WATCHLIST];
}

export function saveWatchlist(symbols: string[]): void {
  writeJson(KEY_WATCHLIST, [...new Set(symbols.filter(Boolean))]);
}

export interface WatchlistGroup {
  id: string;
  name: string;
  symbols: string[];
}

const KEY_WATCHLISTS = "tqsdk.watchlists.v2";
const KEY_ACTIVE_WATCHLIST = "tqsdk.watchlists.active.v2";

function newListId(): string {
  if (typeof crypto !== "undefined" && "randomUUID" in crypto) {
    return crypto.randomUUID();
  }
  return `list-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
}

function sanitizeGroup(value: unknown): WatchlistGroup | null {
  if (!value || typeof value !== "object") return null;
  const row = value as Record<string, unknown>;
  if (typeof row.id !== "string" || typeof row.name !== "string") return null;
  const symbols = Array.isArray(row.symbols)
    ? [...new Set(row.symbols.filter((item): item is string => typeof item === "string"))]
    : [];
  return { id: row.id, name: row.name, symbols };
}

/**
 * Watchlists are versioned independently from the old single-list key.
 * Existing v1 arrays are migrated into one "默认" group.
 */
export function readWatchlists(): { groups: WatchlistGroup[]; activeId: string } {
  try {
    const raw = window.localStorage.getItem(KEY_WATCHLISTS);
    if (raw) {
      const parsed = JSON.parse(raw) as unknown;
      if (Array.isArray(parsed)) {
        const groups = parsed
          .map(sanitizeGroup)
          .filter((group): group is WatchlistGroup => group !== null);
        if (groups.length > 0) {
          const storedActive = window.localStorage.getItem(KEY_ACTIVE_WATCHLIST);
          const activeId = groups.some((group) => group.id === storedActive)
            ? (storedActive as string)
            : groups[0].id;
          return { groups, activeId };
        }
      }
    }
  } catch {
    // migrate/fallback below
  }
  const migrated = readWatchlist();
  const first: WatchlistGroup = { id: "default", name: "默认", symbols: migrated };
  return { groups: [first], activeId: first.id };
}

export function saveWatchlists(groups: WatchlistGroup[], activeId: string): void {
  const normalized = groups
    .map((group) => ({
      ...group,
      name: group.name.trim() || "未命名",
      symbols: [...new Set(group.symbols.filter(Boolean))],
    }))
    .filter((group) => group.id);
  writeJson(KEY_WATCHLISTS, normalized);
  try {
    window.localStorage.setItem(KEY_ACTIVE_WATCHLIST, activeId);
  } catch {
    // ignore
  }
}

export function createWatchlistGroup(name: string, symbols: string[] = []): WatchlistGroup {
  return { id: newListId(), name: name.trim() || "新自选", symbols: [...new Set(symbols)] };
}

export function readSelected(): string {
  try {
    const query = new URLSearchParams(window.location.search).get("symbol");
    if (query && query.includes(".")) return query;
    return window.localStorage.getItem(KEY_SELECTED) || DEFAULT_WATCHLIST[0];
  } catch {
    return DEFAULT_WATCHLIST[0];
  }
}

export function saveSelected(symbol: string): void {
  try {
    window.localStorage.setItem(KEY_SELECTED, symbol);
  } catch {
    // ignore
  }
}

export function readPeriod(): string {
  try {
    return window.localStorage.getItem(KEY_PERIOD) || "1m";
  } catch {
    return "1m";
  }
}

export function savePeriod(period: string): void {
  try {
    window.localStorage.setItem(KEY_PERIOD, period);
  } catch {
    // ignore
  }
}

export function readChartMode(): "kline" | "time" {
  try {
    const query = new URLSearchParams(window.location.search).get("mode");
    if (query === "time" || query === "kline") return query;
    return window.localStorage.getItem(KEY_CHART_MODE) === "time" ? "time" : "kline";
  } catch {
    return "kline";
  }
}

export function saveChartMode(mode: "kline" | "time"): void {
  try {
    window.localStorage.setItem(KEY_CHART_MODE, mode);
  } catch {
    // ignore
  }
}

export type Density = "standard" | "compact";
export type ChartGrid = "1x1" | "2x2" | "2x4";

const KEY_DENSITY = "tqsdk.workspace.density.v1";
const KEY_FOCUS = "tqsdk.workspace.focus.v1";
const KEY_CHART_GRID = "tqsdk.workspace.chartGrid.v1";
const KEY_GRID_SYMBOLS = "tqsdk.workspace.gridSymbols.v1";
const KEY_BOTTOM_PANEL = "tqsdk.workspace.bottomPanel.v1";

export function readDensity(): Density {
  try {
    const saved = window.localStorage.getItem(KEY_DENSITY);
    return saved === "standard" ? "standard" : "compact";
  } catch {
    return "compact";
  }
}

export function saveDensity(density: Density): void {
  try {
    window.localStorage.setItem(KEY_DENSITY, density);
  } catch {
    // ignore
  }
}

export function readFocusMode(): boolean {
  try {
    return window.localStorage.getItem(KEY_FOCUS) === "1";
  } catch {
    return false;
  }
}

export function saveFocusMode(enabled: boolean): void {
  try {
    window.localStorage.setItem(KEY_FOCUS, enabled ? "1" : "0");
  } catch {
    // ignore
  }
}

export function readChartGrid(): ChartGrid {
  try {
    const saved = window.localStorage.getItem(KEY_CHART_GRID);
    if (saved === "2x2" || saved === "2x4") return saved;
  } catch {
    // ignore
  }
  return "1x1";
}

export function saveChartGrid(grid: ChartGrid): void {
  try {
    window.localStorage.setItem(KEY_CHART_GRID, grid);
  } catch {
    // ignore
  }
}

export function readGridSymbols(): string[] {
  const saved = readJson<unknown>(KEY_GRID_SYMBOLS, []);
  if (!Array.isArray(saved)) return [];
  return [...new Set(saved.filter((item): item is string => typeof item === "string"))];
}

export function saveGridSymbols(symbols: string[]): void {
  writeJson(KEY_GRID_SYMBOLS, [...new Set(symbols.filter(Boolean))].slice(0, 8));
}

export function readBottomPanelOpen(): boolean {
  try {
    return window.localStorage.getItem(KEY_BOTTOM_PANEL) !== "0";
  } catch {
    return true;
  }
}

export function saveBottomPanelOpen(open: boolean): void {
  try {
    window.localStorage.setItem(KEY_BOTTOM_PANEL, open ? "1" : "0");
  } catch {
    // private mode / quota: the panel still works for this session.
  }
}

/** Flex weights for the three stacked right-rail panels. */
export type RightRailWeights = [number, number, number];

export interface WorkspaceLayout {
  watchlistWidth: number;
  rightRailWidth: number;
  /** Overall height of the trade desk (tables + order ticket). */
  tradeDeskHeight: number;
  rightRailWeights: RightRailWeights;
}

export type WorkspacePreset = "standard" | "research" | "trading" | "compact";

export const WORKSPACE_PRESETS: Record<
  WorkspacePreset,
  { label: string; description: string; layout: WorkspaceLayout }
> = {
  standard: {
    label: "标准",
    description: "均衡的看盘与下单布局",
    layout: {
      watchlistWidth: 236,
      rightRailWidth: 294,
      tradeDeskHeight: 430,
      rightRailWeights: [1.2, 0.9, 1.1],
    },
  },
  research: {
    label: "研究",
    description: "更宽的图表和自选列表",
    layout: {
      watchlistWidth: 300,
      rightRailWidth: 250,
      tradeDeskHeight: 340,
      rightRailWeights: [1.25, 0.85, 1.05],
    },
  },
  trading: {
    label: "交易",
    description: "更高的持仓表、下单面板和右侧盘口",
    layout: {
      watchlistWidth: 190,
      rightRailWidth: 390,
      tradeDeskHeight: 520,
      rightRailWeights: [1.15, 0.95, 1.15],
    },
  },
  compact: {
    label: "紧凑",
    description: "小屏幕或单屏多窗口",
    layout: {
      watchlistWidth: 180,
      rightRailWidth: 240,
      tradeDeskHeight: 360,
      rightRailWeights: [1.1, 0.8, 1.1],
    },
  },
};

const KEY_WORKSPACE_LAYOUT = "tqsdk.workspace.layout.v1";
const KEY_WORKSPACE_PRESET = "tqsdk.workspace.preset.v1";
export const DEFAULT_WORKSPACE_LAYOUT: WorkspaceLayout = {
  watchlistWidth: 236,
  rightRailWidth: 294,
  tradeDeskHeight: 430,
  rightRailWeights: [1.2, 0.9, 1.1],
};

function clamp(value: unknown, min: number, max: number, fallback: number): number {
  return typeof value === "number" && Number.isFinite(value)
    ? Math.min(max, Math.max(min, Math.round(value)))
    : fallback;
}

function readRightRailWeights(value: unknown): RightRailWeights {
  if (!Array.isArray(value) || value.length !== 3) {
    return [...DEFAULT_WORKSPACE_LAYOUT.rightRailWeights];
  }
  const weights = value.map((entry) =>
    typeof entry === "number" && Number.isFinite(entry)
      ? Math.min(4, Math.max(0.2, entry))
      : 0.2,
  );
  return [weights[0], weights[1], weights[2]];
}

export function readWorkspaceLayout(): WorkspaceLayout {
  // Version 1 stored `tableHeight` (120..520) for the old table-only drag.
  // Migrate usable saved values to the new whole-panel height; small legacy
  // values fall back to a complete 430px ticket so the panel is not cramped.
  const raw = readJson<Partial<WorkspaceLayout> & { tableHeight?: unknown }>(
    KEY_WORKSPACE_LAYOUT,
    {},
  );
  const legacyHeight = clamp(raw.tableHeight, 0, 10_000, 0);
  const tradeDeskFallback =
    legacyHeight >= 280 ? legacyHeight : DEFAULT_WORKSPACE_LAYOUT.tradeDeskHeight;
  return {
    watchlistWidth: clamp(
      raw.watchlistWidth,
      180,
      420,
      DEFAULT_WORKSPACE_LAYOUT.watchlistWidth,
    ),
    rightRailWidth: clamp(
      raw.rightRailWidth,
      220,
      520,
      DEFAULT_WORKSPACE_LAYOUT.rightRailWidth,
    ),
    tradeDeskHeight: clamp(
      raw.tradeDeskHeight,
      280,
      760,
      tradeDeskFallback,
    ),
    rightRailWeights: readRightRailWeights(raw.rightRailWeights),
  };
}

export function saveWorkspaceLayout(layout: WorkspaceLayout): void {
  writeJson(KEY_WORKSPACE_LAYOUT, layout);
}

export function readWorkspacePreset(): WorkspacePreset | "custom" {
  try {
    const raw = window.localStorage.getItem(KEY_WORKSPACE_PRESET);
    if (raw === "standard" || raw === "research" || raw === "trading" || raw === "compact") {
      return raw;
    }
  } catch {
    // ignore
  }
  return "standard";
}

export function saveWorkspacePreset(preset: WorkspacePreset | "custom"): void {
  try {
    window.localStorage.setItem(KEY_WORKSPACE_PRESET, preset);
  } catch {
    // ignore
  }
}


export function readChartDrawings(symbol: string): ChartDrawing[] {
  const all = readJson<Record<string, unknown>>(KEY_DRAWINGS, {});
  const rows = all[symbol];
  return Array.isArray(rows) ? rows.filter(isChartDrawing) : [];
}

export function saveChartDrawings(symbol: string, drawings: ChartDrawing[]): void {
  if (!symbol) return;
  const all = readJson<Record<string, ChartDrawing[]>>(KEY_DRAWINGS, {});
  all[symbol] = drawings;
  writeJson(KEY_DRAWINGS, all);
}

const KEY_OPTION_FOCUS = "tqsdk.options.focus.v1";

function readOptionFocusMap(): Record<string, string> {
  const raw = readJson<Record<string, unknown>>(KEY_OPTION_FOCUS, {});
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return {};
  return Object.fromEntries(
    Object.entries(raw).filter(
      (entry): entry is [string, string] =>
        entry[0].length > 0 && typeof entry[1] === "string" && entry[1].length > 0,
    ),
  );
}

/** Remember the last clicked option contract per underlying/chain. */
export function readOptionFocus(scope: string): string | undefined {
  if (!scope) return undefined;
  return readOptionFocusMap()[scope];
}

export function saveOptionFocus(scope: string, instrumentId: string): void {
  if (!scope || !instrumentId) return;
  const map = readOptionFocusMap();
  map[scope] = instrumentId;
  // Bound the map so switching many option chains does not grow forever.
  writeJson(
    KEY_OPTION_FOCUS,
    Object.fromEntries(Object.entries(map).slice(-64)),
  );
}
