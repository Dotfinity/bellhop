// The JSON API's overview, as openapi.json in the package describes it. Every URL is relative to the page, so the
// dashboard works under any path base and behind a proxy.

export const jobStates = [
  "scheduled",
  "enqueued",
  "processing",
  "succeeded",
  "failed",
  "deadLettered",
  "cancelled",
  "awaiting",
  "unroutable",
] as const;

export type JobStateName = (typeof jobStates)[number];

export interface WorkerNode {
  node: string;
  alive: boolean;
  lastHeartbeatAt: string;
}

export interface WorkerStatus {
  running: boolean;
  lastSeenAt: string | null;
}

export interface Overview {
  counts: Record<JobStateName, number>;
  recent: { seconds: number; succeeded: number; failedAttempts: number };
  nodes: WorkerNode[];
  worker: WorkerStatus;
}

export const overviewUrl = "api/overview";
export const eventsUrl = "api/events";

export class ApiError extends Error {
  constructor(readonly status: number) {
    super(
      status === 401 || status === 403
        ? "You are not allowed to view the dashboard any more; sign in again and reload the page."
        : status === 503
          ? "The dashboard cannot read the store right now; it keeps trying."
          : `The dashboard's server answered ${status}; it keeps trying.`,
    );
  }
}

export async function fetchOverview(signal?: AbortSignal): Promise<Overview> {
  const response = await fetch(overviewUrl, { headers: { Accept: "application/json" }, cache: "no-store", signal });
  if (!response.ok) {
    throw new ApiError(response.status);
  }

  // A host whose sign-in expired may redirect to its login page, which answers 200 with HTML.
  if (!(response.headers.get("content-type") ?? "").startsWith("application/json")) {
    throw new ApiError(401);
  }

  return (await response.json()) as Overview;
}
