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
  if (value >= 1e11) return Math.floor(value); // milliseconds
  return value * 1000; // seconds
}

function parseTimestamp(value: number | string | null | undefined): number | null {
  if (typeof value === "number") {
    if (!Number.isFinite(value) || value <= 0) return null;
    return timestampMilliseconds(value);
  }
  if (typeof value !== "string") return null;
  const text = value.trim();
  if (!text) return null;
  if (/^\d+(?:\.\d+)?$/.test(text)) {
    const numeric = Number(text);
    if (!Number.isFinite(numeric) || numeric <= 0) return null;
    return timestampMilliseconds(numeric);
  }
  const compact = text.match(
    /^(\d{4})-?(\d{2})-?(\d{2})[ T](\d{2}):?(\d{2}):?(\d{2})(?:\.(\d{1,9}))?$/,
  );
  if (compact) {
    const fraction = (compact[7] ?? "").padEnd(3, "0").slice(0, 3);
    const milliseconds = Date.UTC(
      Number(compact[1]),
      Number(compact[2]) - 1,
      Number(compact[3]),
      Number(compact[4]) - 8,
      Number(compact[5]),
      Number(compact[6]),
      Number(fraction),
    );
    return Number.isFinite(milliseconds) ? milliseconds : null;
  }
  const parsed = Date.parse(text);
  return Number.isFinite(parsed) ? parsed : null;
}

/** Full exchange-local datetime: YYYY-MM-DD HH:mm:ss.SSS (Asia/Shanghai). */
export function tradeDateTime(value?: number | string | null): string {
  const milliseconds = parseTimestamp(value);
  if (milliseconds === null) return "—";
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
