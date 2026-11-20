export type PositionColumnId =
  | "symbol"
  | "name"
  | "direction"
  | "total"
  | "openAverage"
  | "lastPrice"
  | "margin"
  | "profit"
  | "profitRatio"
  | "marketValue"
  | "capitalRatio";

export interface PositionColumnPreference {
  id: PositionColumnId;
  visible: boolean;
  width: number;
}

const KEY_POSITION_COLUMNS = "tqsdk.table.positions.columns.v1";

const DEFAULT_WIDTHS: Record<PositionColumnId, number> = {
  symbol: 136,
  name: 132,
  direction: 58,
  total: 78,
  openAverage: 96,
  lastPrice: 96,
  margin: 108,
  profit: 108,
  profitRatio: 92,
  marketValue: 112,
  capitalRatio: 92,
};

const ORDER: PositionColumnId[] = [
  "symbol",
  "name",
  "direction",
  "total",
  "openAverage",
  "lastPrice",
  "margin",
  "profit",
  "profitRatio",
  "marketValue",
  "capitalRatio",
];

export const POSITION_COLUMN_LABELS: Record<PositionColumnId, string> = {
  symbol: "合约",
  name: "合约名",
  direction: "多空",
  total: "持仓数",
  openAverage: "开仓均价",
  lastPrice: "最新价",
  margin: "保证金",
  profit: "浮动盈亏",
  profitRatio: "浮盈比例",
  marketValue: "持仓市值",
  capitalRatio: "资金占比",
};

export const DEFAULT_POSITION_COLUMNS: PositionColumnPreference[] = ORDER.map((id) => ({
  id,
  visible: true,
  width: DEFAULT_WIDTHS[id],
}));

function clampWidth(value: unknown, fallback: number): number {
  return typeof value === "number" && Number.isFinite(value)
    ? Math.min(320, Math.max(48, Math.round(value)))
    : fallback;
}

function sanitize(value: unknown): PositionColumnPreference[] {
  if (!Array.isArray(value)) return DEFAULT_POSITION_COLUMNS.map((item) => ({ ...item }));
  const byId = new Map<PositionColumnId, PositionColumnPreference>();
  for (const raw of value) {
    if (!raw || typeof raw !== "object") continue;
    const row = raw as Record<string, unknown>;
    const id = row.id;
    if (typeof id !== "string" || !ORDER.includes(id as PositionColumnId)) continue;
    byId.set(id as PositionColumnId, {
      id: id as PositionColumnId,
      visible: row.visible !== false,
      width: clampWidth(row.width, DEFAULT_WIDTHS[id as PositionColumnId]),
    });
  }
  const result = [...byId.values()];
  for (const id of ORDER) {
    if (!byId.has(id)) {
      result.push({ id, visible: true, width: DEFAULT_WIDTHS[id] });
    }
  }
  if (!result.some((row) => row.visible && row.id === "symbol")) {
    const symbol = result.find((row) => row.id === "symbol");
    if (symbol) symbol.visible = true;
  }
  return result;
}

export function readPositionColumns(): PositionColumnPreference[] {
  try {
    const raw = window.localStorage.getItem(KEY_POSITION_COLUMNS);
    return raw ? sanitize(JSON.parse(raw)) : DEFAULT_POSITION_COLUMNS.map((item) => ({ ...item }));
  } catch {
    return DEFAULT_POSITION_COLUMNS.map((item) => ({ ...item }));
  }
}

export function savePositionColumns(columns: PositionColumnPreference[]): void {
  try {
    window.localStorage.setItem(KEY_POSITION_COLUMNS, JSON.stringify(sanitize(columns)));
  } catch {
    // private mode / quota: keep the in-memory configuration.
  }
}

export function resetPositionColumns(): PositionColumnPreference[] {
  return DEFAULT_POSITION_COLUMNS.map((item) => ({ ...item }));
}
