// IANA time zones as the browser knows them, and wall-clock times read in one of them.

let zoneList: string[] | null = null;

// The browser's own zone, which zone choices start from; UTC where the browser names none.
export function browserZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
  } catch {
    return "UTC";
  }
}

// Every zone the browser supports, sorted, with UTC and the browser's own zone among them: an older browser without
// Intl.supportedValuesOf offers just those two.
export function timeZones(): string[] {
  if (zoneList === null) {
    let supported: string[] = [];
    try {
      supported = Intl.supportedValuesOf("timeZone");
    } catch {
      supported = [];
    }

    zoneList = [...new Set([...supported, "UTC", browserZone()])].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
  }

  return zoneList;
}

const formatters = new Map<string, Intl.DateTimeFormat>();

function formatter(zone: string): Intl.DateTimeFormat {
  let format = formatters.get(zone);
  if (format === undefined) {
    format = new Intl.DateTimeFormat("en-US", {
      timeZone: zone,
      hourCycle: "h23",
      year: "numeric",
      month: "2-digit",
      day: "2-digit",
      hour: "2-digit",
      minute: "2-digit",
      second: "2-digit",
      era: "short",
    });
    formatters.set(zone, format);
  }

  return format;
}

interface Wall {
  year: number;
  month: number;
  day: number;
  hour: number;
  minute: number;
  second: number;
}

function utcMs(wall: Wall): number {
  const date = new Date(0);
  date.setUTCFullYear(wall.year, wall.month - 1, wall.day);
  date.setUTCHours(wall.hour, wall.minute, wall.second, 0);
  return date.getTime();
}

function wallAt(ms: number, zone: string): Wall {
  const parts: Record<string, string> = {};
  for (const part of formatter(zone).formatToParts(new Date(ms))) {
    parts[part.type] = part.value;
  }

  const year = Number(parts.year);
  return {
    year: parts.era === "BC" ? 1 - year : year,
    month: Number(parts.month),
    day: Number(parts.day),
    hour: Number(parts.hour),
    minute: Number(parts.minute),
    second: Number(parts.second),
  };
}

// The zone's offset from UTC at an instant, in whole minutes.
function offsetMinutes(ms: number, zone: string): number {
  const whole = Math.floor(ms / 1000) * 1000;
  return Math.round((utcMs(wallAt(whole, zone)) - whole) / 60_000);
}

const pad = (n: number, width = 2) => String(Math.abs(n)).padStart(width, "0");

// The instant a date ("yyyy-MM-dd") and a time ("HH:mm" or "HH:mm:ss") name in a zone, as ISO 8601 with the zone's
// offset at that instant, or null when they are not a date and a time. A time the zone repeats at a daylight-saving
// change is its first instance; one it skips is moved on by the gap, as JavaScript's Temporal does by default.
export function zonedInstant(date: string, time: string, zone: string): string | null {
  const d = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  const t = /^(\d{2}):(\d{2})(?::(\d{2}))?$/.exec(time);
  if (d === null || t === null) {
    return null;
  }

  const wall: Wall = {
    year: Number(d[1]),
    month: Number(d[2]),
    day: Number(d[3]),
    hour: Number(t[1]),
    minute: Number(t[2]),
    second: Number(t[3] ?? "0"),
  };
  if (wall.hour > 23 || wall.minute > 59 || wall.second > 59) {
    return null;
  }

  const local = utcMs(wall);
  const checked = new Date(local);
  if (checked.getUTCMonth() + 1 !== wall.month || checked.getUTCDate() !== wall.day) {
    return null;
  }

  let instant: number;
  try {
    const before = offsetMinutes(local - 86_400_000, zone);
    const after = offsetMinutes(local + 86_400_000, zone);
    const matching = [...new Set([before, after])]
      .map((offset) => local - offset * 60_000)
      .filter((candidate) => utcMs(wallAt(candidate, zone)) === local);
    instant = matching.length > 0 ? Math.min(...matching) : local - before * 60_000;
  } catch {
    return null;
  }

  const shown = wallAt(instant, zone);
  const offset = offsetMinutes(instant, zone);
  const sign = offset < 0 ? "-" : "+";
  const year = shown.year < 0 ? `-${pad(shown.year, 6)}` : pad(shown.year, 4);
  return (
    `${year}-${pad(shown.month)}-${pad(shown.day)}T${pad(shown.hour)}:${pad(shown.minute)}:${pad(shown.second)}` +
    `${sign}${pad(Math.trunc(Math.abs(offset) / 60))}:${pad(Math.abs(offset) % 60)}`
  );
}
