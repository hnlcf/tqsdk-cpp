export const DIRECTION_LABEL: Record<string, string> = {
  BUY: "买",
  SELL: "卖",
};

export const OFFSET_LABEL: Record<string, string> = {
  OPEN: "开",
  CLOSE: "平",
  CLOSETODAY: "平今",
  CLOSEYESTERDAY: "平昨",
};

const DATE_TIME_FORMATTER = new Intl.DateTimeFormat("en-CA", {
  timeZone: "Asia/Shanghai",
  year: "numeric",
  month: "2-digit",
  day: "2-digit",
  hour: "2-digit",
  minute: "2-digit",
  second: "2-digit",
  hour12: false,
});

function timestampMilliseconds(value: number): number {
  if (value >= 1e17) return Math.floor(value / 1e6); // nanoseconds
  if (value >= 1e14) return Math.floor(value / 1e3); // microseconds
  if (value >= 1e11) return value; // milliseconds
  return value * 1000; // seconds
}

/** Full exchange-local datetime: YYYY-MM-DD HH:mm:ss.SSS (Asia/Shanghai). */
export function tradeDateTime(value?: number): string {
  if (!value || !Number.isFinite(value)) return "—";
  const milliseconds = timestampMilliseconds(value);
  const date = new Date(milliseconds);
  if (Number.isNaN(date.getTime())) return "—";
  const parts = DATE_TIME_FORMATTER.formatToParts(date);
  const pick = (type: Intl.DateTimeFormatPartTypes) =>
    parts.find((part) => part.type === type)?.value ?? "";
  const fraction = String(date.getMilliseconds()).padStart(3, "0");
  return `${pick("year")}-${pick("month")}-${pick("day")} ${pick("hour")}:${pick(
    "minute",
  )}:${pick("second")}.${fraction}`;
}

export function ratioText(value: number | null): string {
  return value === null || !Number.isFinite(value) ? "—" : `${(value * 100).toFixed(2)}%`;
}
