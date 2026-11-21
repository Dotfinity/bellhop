import { filterQuery, filterValue, isJobId, jobFilterKeys, type JobFilters } from "@/lib/api";

// The dashboard's pages are fragments of one document ("#/jobs?state=failed"), so its relative asset and API URLs
// resolve the same on every page, under any path base, with no server-side route per page.
export type Route =
  | { page: "overview" }
  | { page: "jobs"; filters: JobFilters }
  | { page: "job"; id: string }
  | { page: "notFound" };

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

  if (segments[0] === "jobs" && (segments.length === 1 || (segments.length === 2 && segments[1] === ""))) {
    const params = new URLSearchParams(query);
    const filters: JobFilters = {};
    for (const key of jobFilterKeys) {
      const value = filterValue(key, params.get(key));
      if (value) {
        filters[key] = value;
      }
    }

    return { page: "jobs", filters };
  }

  if (segments[0] === "jobs" && segments.length === 2) {
    return { page: "job", id: decode(segments[1]) };
  }

  return { page: "notFound" };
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

// Null for an id that is not one the store gives, so no link is ever built from other text.
export function jobHash(id: string): string | null {
  return isJobId(id) ? `#/jobs/${encodeURIComponent(id)}` : null;
}

// The shell's nav link that stands for a route: a job's page belongs to the jobs list.
export function navHref(route: Route): string | null {
  switch (route.page) {
    case "overview":
      return "#/";
    case "jobs":
    case "job":
      return "#/jobs";
    default:
      return null;
  }
}
