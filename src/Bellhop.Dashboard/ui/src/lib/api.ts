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
  // The first worker nodes by id; moreNodes says whether the store has others, which the nodes page lists.
  nodes: WorkerNode[];
  moreNodes: boolean;
  worker: WorkerStatus;
}

export const overviewUrl = "api/overview";
export const eventsUrl = "api/events";

export class ApiError extends Error {
  // detail is the server's problem detail, shown for a refused query or an unknown job; it is text, never markup.
  constructor(
    readonly status: number,
    readonly detail: string | null = null,
  ) {
    super(
      (status === 400 || status === 404) && detail
        ? detail
        : status === 401 || status === 403
          ? "You are not allowed to view the dashboard any more; sign in again and reload the page."
          : status === 503
            ? "The dashboard cannot read the store right now; it keeps trying."
            : `The dashboard's server answered ${status}; it keeps trying.`,
    );
  }
}

async function problemDetail(response: Response): Promise<string | null> {
  if (!(response.headers.get("content-type") ?? "").startsWith("application/problem+json")) {
    return null;
  }

  try {
    const problem = (await response.json()) as { detail?: unknown };
    return typeof problem.detail === "string" ? problem.detail : null;
  } catch {
    return null;
  }
}

export const unknownJobText = "No job has this id.";

const missingDetail: Record<number, string> = {
  400: "The dashboard's server refused this request.",
  404: unknownJobText,
};

// withDetail: whether a 400 or 404 is about what was asked for, so the server's detail is worth showing.
async function fetchJson<T>(url: string, signal: AbortSignal | undefined, withDetail: boolean): Promise<T> {
  const response = await fetch(url, { headers: { Accept: "application/json" }, cache: "no-store", signal });
  if (!response.ok) {
    const asked = withDetail && (response.status === 400 || response.status === 404);
    throw new ApiError(response.status, asked ? ((await problemDetail(response)) ?? missingDetail[response.status]) : null);
  }

  // A host whose sign-in expired may redirect to its login page, which answers 200 with HTML.
  if (!(response.headers.get("content-type") ?? "").startsWith("application/json")) {
    throw new ApiError(401);
  }

  return (await response.json()) as T;
}

export function fetchOverview(signal?: AbortSignal): Promise<Overview> {
  return fetchJson<Overview>(overviewUrl, signal, false);
}

// The jobs list's filters, named as the JSON API's query parameters; the page keeps them in its URL fragment too.
export const jobFilterKeys = ["state", "name", "queue", "tag", "correlationId", "parent", "from", "before", "after"] as const;

export type JobFilterKey = (typeof jobFilterKeys)[number];

export type JobFilters = Partial<Record<JobFilterKey, string>>;

export interface JobSummary {
  id: string;
  name: string;
  queue: string;
  state: JobStateName;
  priority: number;
  attempt: number;
  maxAttempts: number;
  createdAt: string;
  scheduledAt: string | null;
  retryAt: string | null;
  parentId: string | null;
  // Only the fraction: a list cannot mask the report's message, which the job's detail shows.
  progress: { fraction: number } | null;
}

export interface JobListPage {
  jobs: JobSummary[];
  next: string | null;
}

export type AttemptOutcome =
  | "running"
  | "succeeded"
  | "failed"
  | "timedOut"
  | "interrupted"
  | "releasedAtShutdown"
  | "cancelled"
  | "ended";

export interface JobTransition {
  from: JobStateName | null;
  to: JobStateName;
  at: string;
  node: string;
  reason: string;
}

export interface JobAttempt {
  number: number;
  node: string;
  startedAt: string | null;
  endedAt: string | null;
  outcome: AttemptOutcome;
  reason: string | null;
  failure: { exceptionType: string; message: string; stackTrace: string } | null;
  detachment: "abandoned" | "leaseLost" | null;
}

export interface JobProgress {
  fraction: number;
  message: string | null;
  attempt: number;
  reportedAt: string;
}

export type LogLevelName = "trace" | "debug" | "information" | "warning" | "error" | "critical";

export interface JobLogLine {
  at: string;
  level: LogLevelName;
  category: string;
  message: string;
  properties: { key: string; value: string | null }[];
  exception: string | null;
  attempt: number;
}

export interface JobLog {
  lines: JobLogLine[];
  truncated: boolean;
}

export interface JobDetail extends Omit<JobSummary, "progress"> {
  cancellationRequested: boolean;
  payload: string;
  parameters: { key: string; value: string }[];
  traceId: string | null;
  traceParent: string | null;
  timeline: JobTransition[];
  attempts: JobAttempt[];
  progress: JobProgress | null;
  log: JobLog;
  children: JobSummary[];
  moreChildren: boolean;
  continuationCondition: ContinuationConditionName | null;
  parent: JobSummary | null;
  batchId: string | null;
  batch: JobBatch | null;
  // A link AddJobLink registered for the job's type, to a page of the application's own.
  link: { text: string; url: string } | null;
}

export type ContinuationConditionName = "onSuccess" | "onFailure" | "onCompletion" | "onBatchSucceeded" | "onBatchCompleted";

export interface JobBatch {
  id: string;
  name: string;
  state: "open" | "succeeded" | "completed";
  memberCount: number;
}

// A job event of the job's stream: the detail, whose log comes in log events.
export type JobStreamDetail = Omit<JobDetail, "log">;

// A log event of the job's stream: the lines from the one numbered from, which replace every line from there on.
export interface JobLogUpdate {
  from: number;
  lines: JobLogLine[];
  truncated: boolean;
}

// The ids the store gives jobs. Only an id of this form is put in a link or a request path.
const jobIdPattern = /^[a-z0-9_-]{1,64}$/;

export function isJobId(id: string): boolean {
  return jobIdPattern.test(id);
}

export function jobsUrl(filters: JobFilters): string {
  const query = filterQuery(filters);
  return query === "" ? "api/jobs" : `api/jobs?${query}`;
}

export function jobUrl(id: string): string {
  return `api/jobs/${encodeURIComponent(id)}`;
}

export function jobEventsUrl(id: string): string {
  return `${jobUrl(id)}/events`;
}

// A tag or correlation id is filed exactly as it was set, blanks included, so only the other filters are trimmed.
export function filterValue(key: JobFilterKey, value: string | null | undefined): string | undefined {
  const kept = key === "tag" || key === "correlationId" ? value : value?.trim();
  return kept ? kept : undefined;
}

// Empty filters are left out, in a fixed order so the same filters give the same URL.
export function filterQuery(filters: JobFilters): string {
  const query = new URLSearchParams();
  for (const key of jobFilterKeys) {
    const value = filterValue(key, filters[key]);
    if (value) {
      query.set(key, value);
    }
  }

  return query.toString();
}

export function fetchJobs(url: string, signal: AbortSignal): Promise<JobListPage> {
  return fetchJson<JobListPage>(url, signal, true);
}

export function fetchJob(url: string, signal: AbortSignal): Promise<JobDetail> {
  return fetchJson<JobDetail>(url, signal, true);
}

export type RecurringOrigin = "code" | "configuration" | "runtime";

export type RecurringState = "active" | "paused" | "orphaned";

export type TimeMode = "utc" | "local";

export type RecurringOutcomeKind = "succeeded" | "deadLettered" | "cancelled" | "skipped";

export interface RecurringOutcome {
  kind: RecurringOutcomeKind;
  occurrenceId: string;
  scheduledFor: string;
  jobId: string | null;
  skipReason: string | null;
  at: string;
}

export type MisfirePolicyName = "runOnce" | "skip" | "runAll";

export type OverlapPolicyName = "skip" | "queue" | "allow" | "cancelPrevious";

export interface RecurringJob {
  name: string;
  origin: RecurringOrigin;
  state: RecurringState;
  jobName: string;
  schedule: string;
  timeMode: TimeMode;
  // "UTC" in UTC mode, else the IANA id.
  timeZone: string;
  editable: boolean;
  misfirePolicy: MisfirePolicyName;
  maxRunAllOccurrences: number;
  overlapPolicy: OverlapPolicyName;
  maxQueuedOccurrences: number;
  // The validity window's bounds, in UTC; null for none.
  activeFrom: string | null;
  activeUntil: string | null;
  nextRunAt: string | null;
  // In the job's own zone's offset, so they read as the job's wall-clock times.
  nextRuns: string[];
  nextRunsProblem: string | null;
  lastOutcome: RecurringOutcome | null;
}

export interface RecurringList {
  jobs: RecurringJob[];
  // The page's last name, the next page's after; null when no more recurring jobs follow.
  next: string | null;
}

export function recurringUrl(after: string | undefined): string {
  return after === undefined ? "api/recurring" : `api/recurring?${new URLSearchParams({ after }).toString()}`;
}

export function fetchRecurring(url: string, signal: AbortSignal): Promise<RecurringList> {
  return fetchJson<RecurringList>(url, signal, false);
}

// One recurring job, found by reading the list's pages in order until one holds its name, as the JSON API has no read
// of one job; null once every page is read without it. Each request reads one page.
export async function findRecurringJob(name: string, signal: AbortSignal): Promise<{ job: RecurringJob | null }> {
  let after: string | undefined;
  for (;;) {
    const page = await fetchRecurring(recurringUrl(after), signal);
    const job = page.jobs.find((j) => j.name === name);
    if (job !== undefined || page.next === null) {
      return { job: job ?? null };
    }

    after = page.next;
  }
}

export interface SchedulePreview {
  // "UTC" in UTC mode, else the IANA id given.
  timeZone: string;
  // In that zone's offset at each instant, so they read as wall-clock times there.
  occurrences: string[];
}

// name: the stored job whose schedule is edited, so its validity window trims the preview; null for a new job.
export function schedulePreviewUrl(schedule: string, timeMode: TimeMode, timeZone: string | null, name: string | null): string {
  const query = new URLSearchParams({ schedule, timeMode });
  if (timeZone !== null) {
    query.set("timeZone", timeZone);
  }

  if (name !== null) {
    query.set("name", name);
  }

  return `api/recurring/preview?${query.toString()}`;
}

// A refused schedule answers 400 with the server's explanation, which the preview shows.
export function fetchSchedulePreview(url: string, signal: AbortSignal): Promise<SchedulePreview> {
  return fetchJson<SchedulePreview>(url, signal, true);
}

export type OccurrenceStateName = "started" | "waiting" | "skipped";

export type OccurrenceOutcome = "succeeded" | "deadLettered" | "cancelled" | "unfinished" | "jobRemoved" | "waiting" | "skipped";

export interface RecurringHistoryOccurrence {
  id: number;
  state: OccurrenceStateName;
  scheduledFor: string;
  jobId: string | null;
  skipReason: string | null;
  jobState: JobStateName | null;
  outcome: OccurrenceOutcome;
  startedAt: string | null;
  endedAt: string | null;
  // The latest attempt's run time, once the job finished; null otherwise.
  durationSeconds: number | null;
}

export interface RecurringHistory {
  name: string;
  // Newest first, at most 50.
  occurrences: RecurringHistoryOccurrence[];
}

export function recurringHistoryUrl(name: string): string {
  return `api/recurring/history?${new URLSearchParams({ name }).toString()}`;
}

export function fetchRecurringHistory(url: string, signal: AbortSignal): Promise<RecurringHistory> {
  return fetchJson<RecurringHistory>(url, signal, true);
}

export interface QueueStatus {
  name: string;
  // The queue's Enqueued jobs, paused and limit-held ones included.
  depth: number;
  paused: boolean;
  concurrencyLimit: number | null;
}

export interface QueueList {
  maintenanceOn: boolean;
  queues: QueueStatus[];
  // The page's last queue, the next page's after; null when no more queues follow.
  next: string | null;
}

export function queuesUrl(after: string | undefined): string {
  return after === undefined ? "api/queues" : `api/queues?${new URLSearchParams({ after }).toString()}`;
}

export function fetchQueues(url: string, signal: AbortSignal): Promise<QueueList> {
  return fetchJson<QueueList>(url, signal, false);
}

export type NotificationTrigger =
  | "deadLettered"
  | "repeatedFailures"
  | "failureRate"
  | "recurringLate"
  | "nodeLost"
  | "queueDepth"
  | "throttleStarved"
  // A trigger a newer node published that this dashboard has no name for.
  | "unknown";

export interface NotificationRule {
  name: string;
  trigger: NotificationTrigger;
  channel: string;
  // Each trigger reads only some of threshold, window and tolerance; the others are null.
  threshold: number | null;
  // Durations as configuration takes them: [d.]hh:mm:ss[.fffffff].
  window: string | null;
  tolerance: string | null;
  template: string | null;
  cooldown: string;
  origin: "code" | "configuration" | "unknown";
  // A code rule that replaced, as a whole, the configuration's rule of the same name.
  overridesConfiguration: boolean;
}

export interface NotificationLease {
  node: string;
  expiresAt: string;
}

export type NotificationDeliveryState =
  | "pending"
  | "sent"
  | "suppressed"
  | "failed"
  // A state a newer node wrote that this dashboard has no name for.
  | "unknown";

export interface NotificationDelivery {
  id: number;
  rule: string;
  subject: string;
  state: NotificationDeliveryState;
  isTest: boolean;
  isDigest: boolean;
  attempts: number;
  createdAt: string;
  updatedAt: string;
  // Null unless pending.
  nextAttemptAt: string | null;
  // Why the last failed attempt failed, naming at most the channel's host; null while none failed.
  lastError: string | null;
  node: string;
}

export interface Notifications {
  // Null while no node holds an unexpired lease, so no rule is evaluated.
  lease: NotificationLease | null;
  // The rules a lease holder last published; null when none ever were.
  published: { node: string; at: string; rules: NotificationRule[] } | null;
  // The newest deliveries of any state, and the newest failed ones, newest first; at most 50 each.
  deliveries: NotificationDelivery[];
  failed: NotificationDelivery[];
}

export const notificationsUrl = "api/notifications";

export function fetchNotifications(url: string, signal: AbortSignal): Promise<Notifications> {
  return fetchJson<Notifications>(url, signal, false);
}

// A metrics sample a node took of itself; the worker's figures are null on a node without the worker.
export interface NodeSample {
  takenAt: string;
  cpu: number;
  workingSet: number;
  gcHeap: number;
  threadPoolQueue: number;
  inFlight: number;
  concurrency: number | null;
  workerUtilisation: number | null;
}

// One step of a node's history: the mean of each figure over the step's samples, at the last of them.
export interface NodeHistoryPoint {
  at: string;
  cpu: number;
  workingSet: number;
  gcHeap: number;
  threadPoolQueue: number;
  inFlight: number;
  workerUtilisation: number | null;
}

export type NodeHeartbeatState = "alive" | "lost" | "stopped";

export interface NodeStatus {
  node: string;
  worker: boolean;
  // Null for a node without the worker: only worker nodes send heartbeats.
  heartbeat: { lastAt: string; state: NodeHeartbeatState } | null;
  latest: NodeSample | null;
  history: NodeHistoryPoint[];
}

export interface NodeList {
  at: string;
  sampleIntervalSeconds: number;
  historySeconds: number;
  stepSeconds: number;
  nodes: NodeStatus[];
  // The last node id of the store's page, which may not be listed: the next page's after; null when no more follow.
  next: string | null;
}

function pageQuery(after: string | undefined): string {
  return after === undefined ? "" : `?${new URLSearchParams({ after }).toString()}`;
}

export function nodesUrl(after: string | undefined): string {
  return `api/nodes${pageQuery(after)}`;
}

export function nodeEventsUrl(after: string | undefined): string {
  return `api/nodes/events${pageQuery(after)}`;
}

export function fetchNodes(url: string, signal?: AbortSignal): Promise<NodeList> {
  return fetchJson<NodeList>(url, signal, false);
}

export type Permission = "none" | "view" | "operate";

export interface Access {
  principal: string | null;
  authenticated: boolean;
  permission: Permission;
  readOnly: boolean;
  // Whether this dashboard accepts API keys: RequireApiKey() was called on it.
  apiKeys: boolean;
  // Whether an API key authenticated the request, rather than a signed-in user or none.
  byApiKey: boolean;
}

export const accessUrl = "api/access";

export function fetchAccess(url: string, signal: AbortSignal): Promise<Access> {
  return fetchJson<Access>(url, signal, false);
}

export interface StoreReset {
  // When the reset was detected, by the store's clock; it names the reset an acknowledgement is for, so it is sent back as read.
  resetAt: string;
  acknowledged: boolean;
  acknowledgedAt: string | null;
}

export interface StoreResetRecord {
  // Null when the store records no reset, or records none at all.
  reset: StoreReset | null;
}

export const storeResetUrl = "api/store/reset";

export function fetchStoreReset(url: string, signal: AbortSignal): Promise<StoreResetRecord> {
  return fetchJson<StoreResetRecord>(url, signal, false);
}

export type ApiKeyScope = "view" | "operate";

export type ApiKeyState = "active" | "revoked" | "expired";

// A key's record as listed: never the key, which only its creation shows, and never its hash.
export interface ApiKey {
  name: string;
  scope: ApiKeyScope;
  state: ApiKeyState;
  createdBy: string;
  createdAt: string;
  // Null for a key that never expires.
  expiresAt: string | null;
}

export interface ApiKeyList {
  // Whether this dashboard accepts API keys; keys are listed either way, so old ones can be revoked.
  apiKeys: boolean;
  keys: ApiKey[];
  // The last name of the store's page, which may be another dashboard's key: the next page's after; null when no more
  // keys follow.
  next: string | null;
}

export function apiKeysUrl(after: string | undefined): string {
  return after === undefined ? "api/keys" : `api/keys?${new URLSearchParams({ after }).toString()}`;
}

export function apiKeyRecord(key: ApiKey): ApiKey {
  return {
    name: key.name,
    scope: key.scope,
    state: key.state,
    createdBy: key.createdBy,
    createdAt: key.createdAt,
    expiresAt: key.expiresAt,
  };
}

// Only the fields the page shows are kept, so nothing else a server might send lingers in the page's state.
export async function fetchApiKeys(url: string, signal: AbortSignal): Promise<ApiKeyList> {
  const list = await fetchJson<ApiKeyList>(url, signal, false);
  return { apiKeys: list.apiKeys, keys: list.keys.map(apiKeyRecord), next: list.next };
}

// A JSON schema (draft 2020-12) as the launch page reads it: only the keywords its form uses are named.
export interface JsonSchema {
  $ref?: string;
  type?: string | string[];
  title?: string;
  description?: string;
  format?: string;
  pattern?: string;
  writeOnly?: boolean;
  enum?: unknown[];
  oneOf?: JsonSchema[];
  anyOf?: JsonSchema[];
  const?: unknown;
  default?: unknown;
  properties?: Record<string, JsonSchema | boolean>;
  required?: string[];
  additionalProperties?: JsonSchema | boolean;
  items?: JsonSchema | boolean;
  minimum?: number;
  maximum?: number;
  exclusiveMinimum?: number;
  exclusiveMaximum?: number;
  minLength?: number;
  maxLength?: number;
  minItems?: number;
  maxItems?: number;
}

export interface LaunchJobType {
  name: string;
  // Null where the node's serializer cannot describe the payload: it is then given as JSON text.
  schema: JsonSchema | null;
  // The path, on the dashboard's origin, of the module of an editor the application registered for the type.
  editor: string | null;
}

export interface LaunchJobTypes {
  jobTypes: LaunchJobType[];
}

export const launchUrl = "api/launch";

export function fetchLaunchJobTypes(url: string, signal: AbortSignal): Promise<LaunchJobTypes> {
  return fetchJson<LaunchJobTypes>(url, signal, false);
}

export type LaunchKindName = "now" | "schedule" | "recurring";

export interface Launch {
  id: number;
  kind: LaunchKindName;
  jobName: string;
  // The job a now or schedule launch created, which may be gone since; null for a recurring launch.
  jobId: string | null;
  recurringJobName: string | null;
  launchedBy: string;
  launchedAt: string;
}

export interface LaunchList {
  launches: Launch[];
}

export const launchesUrl = "api/launches";

export function fetchLaunches(url: string, signal: AbortSignal): Promise<LaunchList> {
  return fetchJson<LaunchList>(url, signal, false);
}

export interface TagSummary {
  tag: string;
  // How many stored jobs carry the tag, and how many of those succeeded and were dead-lettered.
  jobs: number;
  succeeded: number;
  failed: number;
}

export interface TagList {
  tags: TagSummary[];
  // The store's own cursor of the next page; null when no more tags follow.
  next: string | null;
}

export function tagsUrl(after: string | undefined): string {
  return after === undefined ? "api/tags" : `api/tags?${new URLSearchParams({ after }).toString()}`;
}

export function fetchTags(url: string, signal: AbortSignal): Promise<TagList> {
  return fetchJson<TagList>(url, signal, true);
}

export type RateLimitKind = "fixed" | "sliding";

export interface RateLimit {
  limit: number;
  // As durations are written: [d.]hh:mm:ss[.fffffff].
  window: string;
  kind: RateLimitKind;
}

export interface ThrottleKey {
  key: string;
  // Null when none is set: the key is then a mutex, one job at a time.
  max: number | null;
  rateLimit: RateLimit | null;
  // Processing jobs of every namespace that hold the key, which the Max is judged against.
  running: number;
  // This namespace's processing jobs that hold it, at most 20.
  holders: string[];
  waiting: number;
  // When the longest-waiting job entered Enqueued, by the store's clock; null when none waits.
  waitingSince: string | null;
}

export interface ThrottleList {
  keys: ThrottleKey[];
  next: string | null;
}

export function throttlesUrl(after: string | undefined): string {
  return after === undefined ? "api/throttles" : `api/throttles?${new URLSearchParams({ after }).toString()}`;
}

export function fetchThrottles(url: string, signal: AbortSignal): Promise<ThrottleList> {
  return fetchJson<ThrottleList>(url, signal, true);
}
