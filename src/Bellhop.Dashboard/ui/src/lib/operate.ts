import {
  apiKeyRecord,
  type Access,
  type ApiKey,
  type ApiKeyScope,
  type LaunchKindName,
  type NotificationDelivery,
  type RateLimitKind,
  type StoreResetRecord,
  type TimeMode,
} from "@/lib/api";

// Operate actions. Each is a POST with a JSON body: the server refuses any other content type, which also keeps
// HTML forms on other sites from sending one. Names and queues travel in the body, never in the URL, since they may
// hold "/", "%" or spaces.

export function canOperate(access: Access | null): boolean {
  return access !== null && access.permission === "operate" && !access.readOnly;
}

// Why the page offers no actions, or null when it does or access is not known yet.
export function noActionsText(access: Access | null): string | null {
  if (access === null || canOperate(access)) {
    return null;
  }

  return access.readOnly
    ? "The dashboard is read-only, so it offers no actions."
    : `Actions need operate permission; this session has ${access.permission} permission.`;
}

// The text is the server's problem detail where it gave one: it is text, never markup. errors is a launch's refused
// payload fields, each path with why, when the server gave them.
export class ActionError extends Error {
  constructor(
    readonly status: number,
    message: string,
    readonly errors: FieldErrors | null = null,
  ) {
    super(message);
  }
}

// A payload's refused fields: the JSON property names joined by ".", "[i]" for an item, "" for the payload itself.
export type FieldErrors = Record<string, string[]>;

const unreachableText = "The dashboard's server could not be reached, so the action may or may not have been made.";

function fallbackText(status: number): string {
  switch (status) {
    case 400:
      return "The dashboard's server refused this request.";
    case 401:
      return "You are not signed in any more; sign in again and reload the page.";
    case 403:
      return "This needs operate permission.";
    case 404:
      return "There is nothing stored by this name.";
    case 409:
      return "The dashboard refused this action.";
    case 503:
      return "The dashboard cannot make this action right now; it may or may not have been made.";
    default:
      return `The dashboard's server answered ${status}; the action may or may not have been made.`;
  }
}

interface Problem {
  detail: string | null;
  errors: FieldErrors | null;
}

async function readProblem(response: Response): Promise<Problem> {
  if (!(response.headers.get("content-type") ?? "").startsWith("application/problem+json")) {
    return { detail: null, errors: null };
  }

  try {
    const problem = (await response.json()) as { detail?: unknown; errors?: unknown };
    return {
      detail: typeof problem.detail === "string" && problem.detail !== "" ? problem.detail : null,
      errors: fieldErrors(problem.errors),
    };
  } catch {
    return { detail: null, errors: null };
  }
}

// Only string messages under each path are kept: they are shown as text.
function fieldErrors(value: unknown): FieldErrors | null {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return null;
  }

  const errors: FieldErrors = {};
  for (const [path, messages] of Object.entries(value)) {
    if (Array.isArray(messages)) {
      const texts = messages.filter((m): m is string => typeof m === "string");
      if (texts.length > 0) {
        errors[path] = texts;
      }
    }
  }

  return Object.keys(errors).length > 0 ? errors : null;
}

async function post<T>(url: string, body: Record<string, unknown>): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, {
      method: "POST",
      headers: { Accept: "application/json", "Content-Type": "application/json" },
      body: JSON.stringify(body),
      cache: "no-store",
    });
  } catch {
    throw new ActionError(0, unreachableText);
  }

  if (!response.ok) {
    const problem = await readProblem(response);
    throw new ActionError(response.status, problem.detail ?? fallbackText(response.status), problem.errors);
  }

  // A host whose sign-in expired may redirect to its login page, which answers 200 with HTML.
  if (!(response.headers.get("content-type") ?? "").startsWith("application/json")) {
    throw new ActionError(401, "The dashboard's server did not answer as expected; sign in again, reload the page and check whether the action was made.");
  }

  return (await response.json()) as T;
}

export function actionErrorText(caught: unknown): string {
  return caught instanceof ActionError ? caught.message : unreachableText;
}

export interface Changed {
  // False when it already was in that state, or already had that definition.
  changed: boolean;
}

export type OccurrenceState = "started" | "waiting" | "skipped";

export interface Triggered {
  occurrence: {
    id: string;
    state: OccurrenceState;
    scheduledFor: string;
    jobId: string | null;
    skipReason: string | null;
  };
}

export function triggerRecurring(name: string): Promise<Triggered> {
  return post<Triggered>("api/recurring/trigger", { name });
}

export function pauseRecurring(name: string): Promise<Changed> {
  return post<Changed>("api/recurring/pause", { name });
}

export function resumeRecurring(name: string): Promise<Changed> {
  return post<Changed>("api/recurring/resume", { name });
}

export function editRecurring(name: string, schedule: string, timeMode: TimeMode, timeZone: string | null): Promise<Changed> {
  return post<Changed>("api/recurring/edit", { name, schedule, timeMode, timeZone });
}

export interface RequeueCriteria {
  name?: string;
  queue?: string;
  tag?: string;
  deadLetteredFrom?: string;
  deadLetteredBefore?: string;
  // Goes on after this job, the next of an earlier run with the same criteria.
  after?: string;
}

export interface Requeued {
  requeued: number;
  skippedStateChanged: number;
  skippedKeyHeld: number;
  // The run stopped at the server's bound, so matching jobs may remain; next is where a further run goes on.
  more: boolean;
  next: string | null;
}

export const maxRequeuedPerRun = 1000;

export function requeueDeadLetters(criteria: RequeueCriteria): Promise<Requeued> {
  return post<Requeued>("api/dead-letters/requeue", { ...criteria });
}

export function pauseQueue(queue: string): Promise<Changed> {
  return post<Changed>("api/queues/pause", { queue });
}

export function resumeQueue(queue: string): Promise<Changed> {
  return post<Changed>("api/queues/resume", { queue });
}

export interface NotificationTestRequested {
  // Pending: the node that holds the notification lease sends it.
  delivery: NotificationDelivery;
}

export function sendNotificationTest(rule: string): Promise<NotificationTestRequested> {
  return post<NotificationTestRequested>("api/notifications/test", { rule });
}

// resetAt is the reset as read, so a reset recorded since is not acknowledged unseen: the server refuses it with 409.
export function acknowledgeStoreReset(resetAt: string): Promise<StoreResetRecord> {
  return post<StoreResetRecord>("api/store/reset/acknowledge", { resetAt });
}

// Creating and revoking keys is for operators on the dashboard: a request authenticated by a key is refused both.
export function canManageApiKeys(access: Access | null): boolean {
  return canOperate(access) && access?.byApiKey === false;
}

export interface CreatedApiKey extends ApiKey {
  // The key itself: this is the only answer that ever holds it.
  key: string;
}

// expiresAt is an ISO 8601 instant, "never", or null for the server's default of 90 days.
export async function createApiKey(name: string, scope: ApiKeyScope, expiresAt: string | null): Promise<CreatedApiKey> {
  const created = await post<CreatedApiKey>("api/keys/create", { name, scope, expiresAt });
  return { ...apiKeyRecord(created), key: created.key };
}

export function revokeApiKey(name: string): Promise<Changed> {
  return post<Changed>("api/keys/revoke", { name });
}

export type LaunchMode =
  | { mode: "now" }
  | { mode: "schedule"; date: string; time: string; timeZone: string }
  | { mode: "recurring"; name: string; schedule: string; timeMode: TimeMode; timeZone: string | null };

export interface Launched {
  kind: LaunchKindName;
  jobName: string;
  jobId: string | null;
  recurringJobName: string | null;
  // False when the store failed to record the launch for the recent launches; it was made either way.
  recorded: boolean;
  launchId: number | null;
}

// The payload goes in the body only, never in the URL, so no value of it reaches a log of addresses.
export function launchJob(jobName: string, payload: unknown, mode: LaunchMode): Promise<Launched> {
  return post<Launched>("api/launch", { jobName, payload, ...mode });
}

export type TagAction = "requeue" | "cancel" | "delete";

export interface TaggedJobsResult {
  changed: number;
  skipped: number;
  // The part of skipped that a requeue left because another active job holds the unique key.
  skippedKeyHeld: number;
  // The action took as many jobs as one takes, so more may carry the tag; next is where a further one goes on.
  more: boolean;
  next: string | null;
}

export const maxTaggedPerRun = 1000;

// after is the next of an earlier run on the same tag.
export function actOnTag(action: TagAction, tag: string, after: string | null): Promise<TaggedJobsResult> {
  return post<TaggedJobsResult>(`api/tags/${action}`, after === null ? { tag } : { tag, after });
}

// A number is sent as a JSON number; text that is not one is sent as it is, so the server explains why it is refused.
// null removes the Max.
export function setConcurrencyKeyMax(key: string, max: number | string | null): Promise<Changed> {
  return post<Changed>("api/throttles/max", { key, max });
}

export interface RateLimitInput {
  limit: number | string;
  window: string;
  kind: RateLimitKind;
}

// null removes the rate limit.
export function setRateLimit(key: string, limit: RateLimitInput | null): Promise<Changed> {
  return post<Changed>("api/throttles/rate", limit === null ? { key } : { key, ...limit });
}
