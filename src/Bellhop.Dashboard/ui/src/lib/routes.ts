import { filterQuery, filterValue, isJobId, jobFilterKeys, type JobFilterKey, type JobFilters } from "@/lib/api";

// The dashboard's pages are fragments of one document ("#/jobs?state=failed"), so its relative asset and API URLs
// resolve the same on every page, under any path base, with no server-side route per page.
export type Route =
  | { page: "overview" }
  | { page: "jobs"; filters: JobFilters }
  | { page: "job"; id: string }
  | { page: "recurring"; after?: string }
  | { page: "recurringJob"; name: string }
  | { page: "deadLetters"; filters: DeadLetterFilters }
  | { page: "tags"; after?: string }
  | { page: "queues"; after?: string }
  | { page: "throttles"; after?: string }
  | { page: "nodes"; after?: string }
  | { page: "notifications" }
  | { page: "apiKeys"; after?: string }
  | { page: "launch" }
  | { page: "notFound" };

// The dead letters list is the jobs list in state DeadLettered, filtered by these.
export const deadLetterFilterKeys = ["name", "queue", "tag", "after"] as const;

export type DeadLetterFilters = Partial<Record<(typeof deadLetterFilterKeys)[number], string>>;

export function parseRoute(hash: string): Route {
  const fragment = hash.startsWith("#") ? hash.slice(1) : hash;
  const queryAt = fragment.indexOf("?");
  const path = queryAt < 0 ? fragment : fragment.slice(0, queryAt);
  const query = queryAt < 0 ? "" : fragment.slice(queryAt + 1);

  // Matched by segment: a string literal that starts with a slash would read as an absolute URL in the bundle.
  const segments = path.replace(/^\//, "").split("/");
  if (segments.length === 1 && segments[0] === "") {
    return { page: "overview" };
  }

  const single = segments.length === 1 || (segments.length === 2 && segments[1] === "");
  if (segments[0] === "jobs" && single) {
    return { page: "jobs", filters: readFilters(query, jobFilterKeys) };
  }

  if (segments[0] === "jobs" && segments.length === 2) {
    return { page: "job", id: decode(segments[1]) };
  }

  if (segments[0] === "recurring" && segments.length === 2 && segments[1] !== "") {
    return { page: "recurringJob", name: decode(segments[1]) };
  }

  if (single) {
    switch (segments[0]) {
      case "recurring":
        return { page: "recurring", after: readAfter(query) };
      case "dead-letters":
        return { page: "deadLetters", filters: readFilters(query, deadLetterFilterKeys) };
      case "tags":
        return { page: "tags", after: readAfter(query) };
      case "queues":
        return { page: "queues", after: readAfter(query) };
      case "throttles":
        return { page: "throttles", after: readAfter(query) };
      case "nodes":
        return { page: "nodes", after: readAfter(query) };
      case "notifications":
        return { page: "notifications" };
      case "api-keys":
        return { page: "apiKeys", after: readAfter(query) };
      case "launch":
        return { page: "launch" };
    }
  }

  return { page: "notFound" };
}

function readFilters(query: string, keys: readonly JobFilterKey[]): JobFilters {
  const params = new URLSearchParams(query);
  const filters: JobFilters = {};
  for (const key of keys) {
    const value = filterValue(key, params.get(key));
    if (value) {
      filters[key] = value;
    }
  }

  return filters;
}

// Where a paged list starts: the next of the page before, as the server gave it.
function readAfter(query: string): string | undefined {
  return new URLSearchParams(query).get("after") || undefined;
}

function decode(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

export function jobsHash(filters: JobFilters = {}): string {
  const query = filterQuery(filters);
  return query === "" ? "#/jobs" : `#/jobs?${query}`;
}

export function deadLettersHash(filters: DeadLetterFilters = {}): string {
  const query = filterQuery(filters);
  return query === "" ? "#/dead-letters" : `#/dead-letters?${query}`;
}

export function tagsHash(after?: string): string {
  return after === undefined ? "#/tags" : `#/tags?${new URLSearchParams({ after }).toString()}`;
}

export function throttlesHash(after?: string): string {
  return after === undefined ? "#/throttles" : `#/throttles?${new URLSearchParams({ after }).toString()}`;
}

export function nodesHash(after?: string): string {
  return after === undefined ? "#/nodes" : `#/nodes?${new URLSearchParams({ after }).toString()}`;
}

export function queuesHash(after?: string): string {
  return after === undefined ? "#/queues" : `#/queues?${new URLSearchParams({ after }).toString()}`;
}

export function recurringHash(after?: string): string {
  return after === undefined ? "#/recurring" : `#/recurring?${new URLSearchParams({ after }).toString()}`;
}

export function apiKeysHash(after?: string): string {
  return after === undefined ? "#/api-keys" : `#/api-keys?${new URLSearchParams({ after }).toString()}`;
}

// Null for an id that is not one the store gives, so no link is ever built from other text.
export function jobHash(id: string): string | null {
  return isJobId(id) ? `#/jobs/${encodeURIComponent(id)}` : null;
}

// A recurring job's page. Its name is any text a store keeps, so it is encoded whole, a "/" included.
export function recurringJobHash(name: string): string {
  return `#/recurring/${encodeURIComponent(name)}`;
}

// The shell's nav link that stands for a route: a job's page belongs to the jobs list, a recurring job's to the
// recurring jobs.
export function navHref(route: Route): string | null {
  switch (route.page) {
    case "overview":
      return "#/";
    case "jobs":
    case "job":
      return "#/jobs";
    case "recurring":
    case "recurringJob":
      return "#/recurring";
    case "deadLetters":
      return "#/dead-letters";
    case "tags":
      return "#/tags";
    case "queues":
      return "#/queues";
    case "throttles":
      return "#/throttles";
    case "nodes":
      return "#/nodes";
    case "notifications":
      return "#/notifications";
    case "apiKeys":
      return "#/api-keys";
    case "launch":
      return "#/launch";
    default:
      return null;
  }
}
