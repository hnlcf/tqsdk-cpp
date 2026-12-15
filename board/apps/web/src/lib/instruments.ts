const PRODUCT_NAMES: Record<string, string> = {
  rb: "螺纹钢",
  ru: "天然橡胶",
  hc: "热轧卷板",
  m: "豆粕",
  y: "豆油",
  a: "豆一",
  b: "豆二",
  p: "棕榈油",
  c: "玉米",
  cs: "玉米淀粉",
  jm: "焦煤",
  j: "焦炭",
  i: "铁矿石",
  l: "塑料",
  v: "PVC",
  pp: "聚丙烯",
  eg: "乙二醇",
  eb: "苯乙烯",
  pg: "液化石油气",
  SA: "纯碱",
  TA: "PTA",
  MA: "甲醇",
  CF: "棉花",
  SR: "白糖",
  OI: "菜油",
  RM: "菜粕",
  FG: "玻璃",
  AP: "苹果",
  CJ: "红枣",
  UR: "尿素",
  PF: "短纤",
  PK: "花生",
  PX: "对二甲苯",
  SH: "烧碱",
  EC: "集运指数",
  lh: "生猪",
  jd: "鸡蛋",
  au: "沪金",
  ag: "沪银",
  cu: "沪铜",
  al: "沪铝",
  zn: "沪锌",
  pb: "沪铅",
  ni: "沪镍",
  sn: "沪锡",
  ss: "不锈钢",
  ao: "氧化铝",
  br: "丁二烯橡胶",
  nr: "20号胶",
  bc: "国际铜",
  lu: "低硫燃料油",
  fu: "燃料油",
  bu: "沥青",
  sp: "纸浆",
  IF: "沪深300",
  IC: "中证500",
  IH: "上证50",
  IM: "中证1000",
  T: "10年期国债",
  TF: "5年期国债",
  TS: "2年期国债",
  TL: "30年期国债",
  sc: "原油",
  si: "工业硅",
  lc: "碳酸锂",
  ps: "多晶硅",
};

// Fallback contract multipliers for products where the live quote omits
// volume_multiple (TQ openmd returns 0 for some feeds).
const VOLUME_MULTIPLIERS: Record<string, number> = {
  rb: 10,
  ru: 10,
  hc: 10,
  m: 10,
  y: 10,
  a: 10,
  b: 10,
  p: 10,
  c: 10,
  cs: 10,
  jm: 60,
  j: 100,
  i: 100,
  l: 5,
  v: 5,
  pp: 5,
  eg: 10,
  eb: 5,
  pg: 20,
  SA: 20,
  TA: 5,
  MA: 10,
  CF: 5,
  SR: 10,
  OI: 10,
  RM: 10,
  FG: 20,
  AP: 10,
  CJ: 5,
  UR: 20,
  PF: 5,
  PK: 5,
  PX: 5,
  SH: 30,
  EC: 50,
  lh: 16,
  jd: 10,
  au: 1000,
  ag: 15,
  cu: 5,
  al: 5,
  zn: 5,
  pb: 5,
  ni: 1,
  sn: 1,
  ss: 5,
  ao: 20,
  br: 5,
  nr: 10,
  bc: 5,
  lu: 10,
  fu: 10,
  bu: 10,
  sp: 10,
  IF: 300,
  IC: 200,
  IH: 300,
  IM: 200,
  T: 10000,
  TF: 10000,
  TS: 20000,
  TL: 10000,
  sc: 1000,
  si: 5,
  lc: 1,
  ps: 5,
};

export function productOf(symbol: string): string {
  const contract = symbol.includes(".") ? symbol.slice(symbol.indexOf(".") + 1) : symbol;
  return contract.replace(/\d+$/, "");
}

export function instrumentName(symbol: string): string {
  const product = productOf(symbol);
  const name = PRODUCT_NAMES[product];
  const contract = symbol.includes(".") ? symbol.slice(symbol.indexOf(".") + 1) : symbol;
  return name ? `${name} ${contract}` : contract;
}

export function fallbackVolumeMultiple(symbol: string): number {
  return VOLUME_MULTIPLIERS[productOf(symbol)] ?? 1;
}

export function exchangeOf(symbol: string): string {
  return symbol.includes(".") ? symbol.slice(0, symbol.indexOf(".")) : "";
}

/**
 * Normalize exchange prefix only. CZCE product codes are upper-case; SHFE/DCE/
 * CFFEX/INE/GFEX contract codes preserve their catalog casing (e.g. SHFE.ao2701).
 */
export function normalizeInstrumentId(raw: string): string {
  const value = raw.trim();
  const dot = value.indexOf(".");
  if (dot <= 0) return value;
  const exchange = value.slice(0, dot).toUpperCase();
  const contract = value.slice(dot + 1);
  return `${exchange}.${exchange === "CZCE" ? contract.toUpperCase() : contract}`;
}

export interface FallbackInstrument {
  symbol: string;
  name: string;
  exchange: string;
}

const FALLBACK_SYMBOLS = [
  "SHFE.rb2701",
  "SHFE.ru2701",
  "SHFE.au2701",
  "SHFE.cu2701",
  "DCE.m2701",
  "DCE.jm2701",
  "DCE.y2701",
  "DCE.i2701",
  "CZCE.SA701",
  "CZCE.TA701",
  "CZCE.MA701",
  "CFFEX.IF2611",
  "INE.sc2612",
];

/**
 * Catalog is best-effort: if node has not finished downloading symbol.json,
 * the add box must still be useful for the common contracts and product names.
 */
export function searchFallbackInstruments(query: string): FallbackInstrument[] {
  const value = query.trim().toLowerCase();
  if (!value) return [];
  return FALLBACK_SYMBOLS.map((symbol) => ({
    symbol,
    name: instrumentName(symbol),
    exchange: exchangeOf(symbol),
  }))
    .filter((item) => {
      const haystack = `${item.symbol} ${item.name} ${productOf(item.symbol)}`.toLowerCase();
      return haystack.includes(value);
    })
    .slice(0, 8);
}
