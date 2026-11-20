import type { ChartDrawing } from "../chart/drawings";
import { isChartDrawing } from "../chart/drawings";

export type Theme = "dark" | "light";
export type View = "terminal" | "futures" | "options" | "ops";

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

export interface WorkspaceLayout {
  watchlistWidth: number;
  rightRailWidth: number;
  tableHeight: number;
}

export type WorkspacePreset = "standard" | "research" | "trading" | "compact";

export const WORKSPACE_PRESETS: Record<
  WorkspacePreset,
  { label: string; description: string; layout: WorkspaceLayout }
> = {
  standard: {
    label: "标准",
    description: "均衡的看盘与下单布局",
    layout: { watchlistWidth: 236, rightRailWidth: 294, tableHeight: 260 },
  },
  research: {
    label: "研究",
    description: "更宽的图表和自选列表",
    layout: { watchlistWidth: 300, rightRailWidth: 250, tableHeight: 180 },
  },
  trading: {
    label: "交易",
    description: "更宽的下单面板和持仓表",
    layout: { watchlistWidth: 190, rightRailWidth: 390, tableHeight: 360 },
  },
  compact: {
    label: "紧凑",
    description: "小屏幕或单屏多窗口",
    layout: { watchlistWidth: 180, rightRailWidth: 240, tableHeight: 180 },
  },
};

const KEY_WORKSPACE_LAYOUT = "tqsdk.workspace.layout.v1";
const KEY_WORKSPACE_PRESET = "tqsdk.workspace.preset.v1";
export const DEFAULT_WORKSPACE_LAYOUT: WorkspaceLayout = {
  watchlistWidth: 236,
  rightRailWidth: 294,
  tableHeight: 260,
};

function clamp(value: unknown, min: number, max: number, fallback: number): number {
  return typeof value === "number" && Number.isFinite(value)
    ? Math.min(max, Math.max(min, Math.round(value)))
    : fallback;
}

export function readWorkspaceLayout(): WorkspaceLayout {
  const raw = readJson<Partial<WorkspaceLayout>>(KEY_WORKSPACE_LAYOUT, {});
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
    tableHeight: clamp(raw.tableHeight, 120, 520, DEFAULT_WORKSPACE_LAYOUT.tableHeight),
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
