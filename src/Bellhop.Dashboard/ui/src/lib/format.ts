import type { RecurringHistoryOccurrence } from "@/lib/api";
import { zonedIso } from "@/lib/zones";

const stateLabels: Record<string, string> = {
  scheduled: "Scheduled",
  enqueued: "Enqueued",
  processing: "Processing",
  succeeded: "Succeeded",
  failed: "Failed",
  deadLettered: "Dead-lettered",
  cancelled: "Cancelled",
  awaiting: "Awaiting",
  unroutable: "Unroutable",
};

export function stateLabel(state: string): string {
  return stateLabels[state] ?? state;
}

// In UTC and saying so: showing dates in the browser's time zone is a later change.
export function formatUtc(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return iso;
  }

  return `${date.toISOString().slice(0, 19).replace("T", " ")} UTC`;
}

// A log line's time, to the millisecond: lines of one run are often written within the same second.
export function formatUtcMillis(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return iso;
  }

  return `${date.toISOString().slice(0, 23).replace("T", " ")} UTC`;
}

// A fraction from 0 to 1 as a whole percentage, such as "50%".
export function formatPercent(fraction: number): string {
  return `${Math.round(fraction * 100)}%`;
}

const logLevelLabels: Record<string, string> = {
  trace: "Trace",
  debug: "Debug",
  information: "Information",
  warning: "Warning",
  error: "Error",
  critical: "Critical",
};

export function logLevelLabel(level: string): string {
  return logLevelLabels[level] ?? level;
}

export function formatCount(count: number): string {
  return count.toLocaleString("en-US");
}

const byteUnits = ["B", "KB", "MB", "GB", "TB"];

// A size in bytes in binary units, such as "512 MB" or "1.5 GB".
export function formatBytes(bytes: number): string {
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < byteUnits.length - 1) {
    value /= 1024;
    unit++;
  }

  return `${value >= 10 || unit === 0 ? Math.round(value) : value.toFixed(1)} ${byteUnits[unit]}`;
}

const reasonLabels: Record<string, string> = {
  created: "Created",
  promoted: "Promoted: its scheduled or retry time came",
  claimed: "Claimed by a worker",
  succeeded: "Succeeded",
  unroutable: "Unroutable: no running worker has its handler",
  handlerRegistered: "A worker with its handler started",
  failed: "Failed, to be retried",
  attemptsExhausted: "Failed on its last attempt",
  retryDeclined: "Failed, and the retry policy declined another attempt",
  permanentFailure: "Failed permanently",
  interrupted: "Lease expired (interrupted)",
  timeout: "Timed out",
  shutdown: "Released at shutdown",
  cancelled: "Cancelled",
  requeued: "Requeued",
  superseded: "Superseded by a newer occurrence",
  inlineFailure: "Failed when run inline",
  duplicateAfterReset: "Duplicate after a store reset",
  recreatedAfterReset: "Recreated after a store reset",
};

export function reasonLabel(reason: string): string {
  return reasonLabels[reason] ?? reason;
}

const outcomeLabels: Record<string, string> = {
  running: "Running",
  succeeded: "Succeeded",
  failed: "Failed",
  timedOut: "Timed out",
  interrupted: "Interrupted: its lease expired",
  releasedAtShutdown: "Released at shutdown (not counted)",
  cancelled: "Cancelled",
  ended: "Ended",
};

export function outcomeLabel(outcome: string): string {
  return outcomeLabels[outcome] ?? outcome;
}

const detachmentNotes: Record<string, string> = {
  abandoned:
    "Its node abandoned the handler while it was still running, so it may have run on; nothing it returned or threw was recorded.",
  leaseLost:
    "Its node lost the job's lease while the handler was still running, so it may have run on; nothing it returned or threw was recorded.",
};

export function detachmentNote(detachment: string): string {
  return detachmentNotes[detachment] ?? detachment;
}

// A datetime-local input has no time zone; the jobs filters read it as UTC, and the page says so.
export function fromUtcInput(value: string): string {
  if (/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(value)) {
    return `${value}:00Z`;
  }

  return /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?$/.test(value) ? `${value}Z` : value;
}

export function toUtcInput(iso: string | undefined): string {
  if (!iso) {
    return "";
  }

  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? "" : date.toISOString().slice(0, 16);
}

// Stored payloads are JSON; anything that does not parse is shown as it came. The text is re-indented rather than
// re-serialised, so numbers beyond a double's precision keep their digits.
export function prettyJson(text: string): string {
  try {
    JSON.parse(text);
  } catch {
    return text;
  }

  let out = "";
  let depth = 0;
  let inString = false;
  let escaped = false;
  let opened = false;
  const newLine = () => `\n${"  ".repeat(depth)}`;
  for (const ch of text) {
    if (inString) {
      out += ch;
      if (escaped) {
        escaped = false;
      } else if (ch === "\\") {
        escaped = true;
      } else if (ch === '"') {
        inString = false;
      }
      continue;
    }

    if (ch === " " || ch === "\t" || ch === "\n" || ch === "\r") {
      continue;
    }

    // An empty object or array stays on one line.
    if (opened) {
      opened = false;
      if (ch === "}" || ch === "]") {
        depth--;
        out += ch;
        continue;
      }

      out += newLine();
    }

    switch (ch) {
      case "{":
      case "[":
        depth++;
        opened = true;
        out += ch;
        break;
      case "}":
      case "]":
        depth--;
        out += newLine() + ch;
        break;
      case ",":
        out += `,${newLine()}`;
        break;
      case ":":
        out += ": ";
        break;
      case '"':
        inString = true;
        out += ch;
        break;
      default:
        out += ch;
    }
  }

  return out;
}

const originLabels: Record<string, string> = {
  code: "Code",
  configuration: "Configuration",
  runtime: "Runtime",
  unknown: "Unknown to this dashboard",
};

export function originLabel(origin: string): string {
  return originLabels[origin] ?? origin;
}

const recurringStateLabels: Record<string, string> = {
  active: "Active",
  paused: "Paused",
  orphaned: "Orphaned",
};

export function recurringStateLabel(state: string): string {
  return recurringStateLabels[state] ?? state;
}

const outcomeKindLabels: Record<string, string> = {
  succeeded: "Succeeded",
  deadLettered: "Dead-lettered",
  cancelled: "Cancelled",
  skipped: "Skipped",
};

export function outcomeKindLabel(kind: string): string {
  return outcomeKindLabels[kind] ?? kind;
}

// Each completes "skipped because …".
const skipReasonTexts: Record<string, string> = {
  overlap: "an earlier occurrence was still waiting or running (overlap policy Skip)",
  queueFull: "as many occurrences as the overlap policy allows were already waiting",
  paused: "the job was paused while the occurrence waited",
  orphaned: "the job was orphaned while the occurrence waited",
  removed: "the job was removed while the occurrence waited",
};

export function skipReasonText(reason: string): string {
  return skipReasonTexts[reason] ?? reason;
}

// A recurring job's run as the server gives it, in the job's own zone's offset: shown as that wall-clock time with
// its offset and zone, never converted to the browser's zone.
export function formatZoned(iso: string, zone: string): string {
  const parts = /^(\d{4}-\d{2}-\d{2})T(\d{2}:\d{2})(:\d{2})?(?:\.\d+)?(Z|[+-]\d{2}:\d{2})$/.exec(iso);
  if (parts === null) {
    return `${iso} (${zone})`;
  }

  const [, date, minutes, seconds, offset] = parts;
  const time = seconds === undefined || seconds === ":00" ? minutes : minutes + seconds;
  return `${date} ${time} ${offset === "Z" ? "+00:00" : offset} (${zone})`;
}

export function plural(count: number, one: string, many: string): string {
  return count === 1 ? one : many;
}

const triggerLabels: Record<string, string> = {
  deadLettered: "Dead-lettered job",
  repeatedFailures: "Repeated failures",
  failureRate: "Failure rate",
  recurringLate: "Recurring job late",
  nodeLost: "Node lost",
  queueDepth: "Queue depth",
  throttleStarved: "Throttle starved",
  unknown: "Unknown to this dashboard (published by a newer version)",
};

export function triggerLabel(trigger: string): string {
  return triggerLabels[trigger] ?? trigger;
}

// A duration as the server writes it, [d.]hh:mm:ss[.fffffff], in words: "1 h 30 min"; any other text as it came.
export function formatDuration(text: string): string {
  const parts = /^(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?$/.exec(text);
  if (parts === null) {
    return text;
  }

  const [, days, hours, minutes, seconds, fraction] = parts;
  const words: string[] = [];
  if (days !== undefined && Number(days) > 0) {
    words.push(`${Number(days)} d`);
  }

  if (Number(hours) > 0) {
    words.push(`${Number(hours)} h`);
  }

  if (Number(minutes) > 0) {
    words.push(`${Number(minutes)} min`);
  }

  const fractionText = fraction === undefined ? "" : fraction.replace(/0+$/, "");
  if (Number(seconds) > 0 || fractionText !== "" || words.length === 0) {
    words.push(`${Number(seconds)}${fractionText === "" ? "" : `.${fractionText}`} s`);
  }

  return words.join(" ");
}

const deliveryStateLabels: Record<string, string> = {
  pending: "Pending",
  sent: "Sent",
  suppressed: "Suppressed",
  failed: "Failed",
  unknown: "Unknown to this dashboard (written by a newer version)",
};

export function deliveryStateLabel(state: string): string {
  return deliveryStateLabels[state] ?? state;
}

const apiKeyScopeLabels: Record<string, string> = {
  view: "View",
  operate: "Operate",
};

export function apiKeyScopeLabel(scope: string): string {
  return apiKeyScopeLabels[scope] ?? scope;
}

const apiKeyStateLabels: Record<string, string> = {
  active: "Active",
  revoked: "Revoked",
  expired: "Expired",
};

export function apiKeyStateLabel(state: string): string {
  return apiKeyStateLabels[state] ?? state;
}

// A recurring job's settings, named as the core names them, so they read as in the application's code.
export function misfireText(policy: string, maxRunAll: number): string {
  switch (policy) {
    case "runOnce":
      return "RunOnce";
    case "skip":
      return "Skip";
    case "runAll":
      return `RunAll, at most ${maxRunAll}`;
    default:
      return policy;
  }
}

export function overlapText(policy: string, maxQueued: number): string {
  switch (policy) {
    case "skip":
      return "Skip";
    case "queue":
      return `Queue, at most ${maxQueued} waiting`;
    case "allow":
      return "Allow";
    case "cancelPrevious":
      return "CancelPrevious";
    default:
      return policy;
  }
}

// The validity window's bounds, given in UTC, as wall-clock times in the job's own zone, as its next runs are shown.
export function activeWindowText(activeFrom: string | null, activeUntil: string | null, zone: string): string {
  const at = (iso: string) => formatZoned(zonedIso(iso, zone), zone);
  if (activeFrom !== null && activeUntil !== null) {
    return `From ${at(activeFrom)} until ${at(activeUntil)}`;
  }

  if (activeFrom !== null) {
    return `From ${at(activeFrom)}`;
  }

  return activeUntil !== null ? `Until ${at(activeUntil)}` : "None";
}

// A run time in seconds, as "350 ms", "1.2 s" or "3 min 4 s". Each unit is picked after rounding to it, so 0.9996 s
// reads "1 s", not "1000 ms", and 59.96 s "1 min", not "60 s".
export function formatSeconds(seconds: number): string {
  const milliseconds = Math.round(seconds * 1000);
  if (milliseconds < 1000) {
    return `${milliseconds} ms`;
  }

  const tenths = Number(seconds.toFixed(1));
  if (tenths < 60) {
    return `${tenths} s`;
  }

  const total = Math.round(seconds);
  const words: string[] = [];
  const days = Math.floor(total / 86_400);
  const hours = Math.floor((total % 86_400) / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const rest = total % 60;
  if (days > 0) {
    words.push(`${days} d`);
  }

  if (hours > 0) {
    words.push(`${hours} h`);
  }

  if (minutes > 0) {
    words.push(`${minutes} min`);
  }

  if (rest > 0) {
    words.push(`${rest} s`);
  }

  return words.join(" ");
}

// What an occurrence of a recurring job came to, as its history lists it.
export function occurrenceOutcomeText(occurrence: RecurringHistoryOccurrence): string {
  switch (occurrence.outcome) {
    case "succeeded":
      return "Succeeded";
    case "deadLettered":
      return "Dead-lettered";
    case "cancelled":
      return "Cancelled";
    case "skipped":
      return `Skipped because ${skipReasonText(occurrence.skipReason ?? "")}`;
    case "waiting":
      return "Waiting for the earlier occurrences to finish";
    case "unfinished":
      return occurrence.jobState === null ? "Not finished" : stateLabel(occurrence.jobState);
    case "jobRemoved":
      return "Job no longer stored";
    default:
      return occurrence.outcome;
  }
}
