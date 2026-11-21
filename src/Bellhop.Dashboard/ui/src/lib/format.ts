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

export function formatCount(count: number): string {
  return count.toLocaleString("en-US");
}
