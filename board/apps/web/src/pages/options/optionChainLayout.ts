/// 每一翼从“行权价”向外排列的列顺序。调用侧 call 翼在 DOM 中反转，
/// 保证视觉上始终由内向外：选 / 最新 / 涨跌 / IV / 成交量 / 持仓量 / Greeks。
export const WING_COLUMNS = [
  "select",
  "last",
  "change",
  "iv",
  "volume",
  "oi",
  "delta",
  "gamma",
  "theta",
  "vega",
] as const;

export type WingColumn = (typeof WING_COLUMNS)[number];
export const CALL_COLUMNS = [...WING_COLUMNS].reverse();

export const WING_COLUMN_LABEL: Record<WingColumn, string> = {
  select: "选",
  last: "最新",
  change: "涨跌",
  iv: "IV",
  volume: "成交量",
  oi: "持仓量",
  delta: "Delta",
  gamma: "Gamma",
  theta: "Theta",
  vega: "Vega",
};

export const WING_COLUMN_WIDTH: Record<WingColumn, number> = {
  select: 30,
  last: 70,
  change: 66,
  iv: 56,
  volume: 72,
  oi: 72,
  delta: 60,
  gamma: 60,
  theta: 66,
  vega: 60,
};

export const WING_TABLE_WIDTH = Object.values(WING_COLUMN_WIDTH).reduce(
  (sum, width) => sum + width,
  0,
);
