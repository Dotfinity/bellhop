import type { FormEvent } from "react";
import { JobLink } from "@/components/job-link";
import { StateBadge } from "@/components/state-badge";
import { TextLink } from "@/components/text-link";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchJobs, filterValue, jobStates, jobsUrl, type JobFilterKey, type JobFilters, type JobSummary, type Overview } from "@/lib/api";
import { formatCount, formatUtc, fromUtcInput, stateLabel, toUtcInput } from "@/lib/format";
import { useRefreshed } from "@/lib/refreshed";
import { jobsHash } from "@/lib/routes";
import { cn } from "@/lib/utils";

// The theme's input border is too faint to mark a field's edge at 3:1, so fields here use a darker one.
const fieldBorder = "border-muted-foreground/70";

const selectClass =
  "h-9 w-full min-w-0 rounded-md border bg-background px-3 py-1 text-base shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 md:text-sm dark:bg-input/30";

interface JobsPageProps {
  overview: Overview | null;
  filters: JobFilters;
  refresh: string;
}

// The jobs in the store, newest first, filtered by the fields the URL fragment carries.
export function JobsPage({ overview, filters, refresh }: JobsPageProps) {
  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Jobs</h1>
      <StateChips overview={overview} active={filters.state} />
      <FilterForm key={jobsHash(filters)} filters={filters} />
      <JobResults filters={filters} refresh={refresh} />
    </>
  );
}

function StateChips({ overview, active }: { overview: Overview | null; active: string | undefined }) {
  const chip =
    "inline-flex items-center gap-2 rounded-full border px-3 py-1 text-sm hover:bg-accent focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring aria-[current=true]:border-foreground aria-[current=true]:bg-secondary aria-[current=true]:font-semibold";
  const total = overview === null ? null : jobStates.reduce((sum, state) => sum + overview.counts[state], 0);
  return (
    <ul aria-label="Jobs by state" className="flex flex-wrap gap-2">
      <li>
        <a href={jobsHash()} aria-current={active === undefined ? "true" : undefined} className={chip}>
          All
          {total !== null && <span className="text-muted-foreground tabular-nums">{formatCount(total)}</span>}
        </a>
      </li>
      {jobStates.map((state) => (
        <li key={state}>
          <a
            href={jobsHash({ state })}
            data-state={state}
            aria-current={active === state ? "true" : undefined}
            className={chip}
          >
            {stateLabel(state)}
            {overview !== null && (
              <span className="text-muted-foreground tabular-nums" data-count={overview.counts[state]}>
                {formatCount(overview.counts[state])}
              </span>
            )}
          </a>
        </li>
      ))}
    </ul>
  );
}

const textFilters = [
  { key: "name", label: "Name (exact)" },
  { key: "queue", label: "Queue" },
  { key: "tag", label: "Tag" },
  { key: "correlationId", label: "Correlation id" },
  { key: "parent", label: "Parent job id" },
] as const;

const timeFilters = [
  { key: "from", label: "Created from (UTC)" },
  { key: "before", label: "Created before (UTC)" },
] as const;

function FilterForm({ filters }: { filters: JobFilters }) {
  const apply = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const text = (key: JobFilterKey) => filterValue(key, String(form.get(key) ?? "")) ?? "";
    const next: JobFilters = { state: text("state") };
    for (const { key } of textFilters) {
      next[key] = text(key);
    }

    for (const { key } of timeFilters) {
      next[key] = fromUtcInput(text(key));
    }

    // A new filter starts again from the first page.
    window.location.hash = jobsHash(next);
  };

  return (
    <form onSubmit={apply} aria-labelledby="filters-heading" className="flex flex-col gap-4 rounded-xl border p-4">
      <h2 id="filters-heading" className="text-lg font-medium">
        Filters
      </h2>
      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <div className="flex flex-col gap-1.5">
          <label htmlFor="filter-state" className="text-sm font-medium">
            State
          </label>
          <select id="filter-state" name="state" defaultValue={filters.state ?? ""} className={cn(selectClass, fieldBorder)}>
            <option value="">Any state</option>
            {jobStates.map((state) => (
              <option key={state} value={state}>
                {stateLabel(state)}
              </option>
            ))}
          </select>
        </div>
        {textFilters.map(({ key, label }) => (
          <div key={key} className="flex flex-col gap-1.5">
            <label htmlFor={`filter-${key}`} className="text-sm font-medium">
              {label}
            </label>
            <Input id={`filter-${key}`} name={key} defaultValue={filters[key] ?? ""} autoComplete="off" className={fieldBorder} />
          </div>
        ))}
        {timeFilters.map(({ key, label }) => (
          <div key={key} className="flex flex-col gap-1.5">
            <label htmlFor={`filter-${key}`} className="text-sm font-medium">
              {label}
            </label>
            <Input
              id={`filter-${key}`}
              name={key}
              type="datetime-local"
              defaultValue={toUtcInput(filters[key])}
              className={fieldBorder}
            />
          </div>
        ))}
      </div>
      <div className="flex flex-wrap gap-3">
        <Button type="submit">Apply filters</Button>
        <Button asChild variant="outline">
          <a href={jobsHash()}>Clear</a>
        </Button>
      </div>
    </form>
  );
}

function JobResults({ filters, refresh }: { filters: JobFilters; refresh: string }) {
  const { data, error, loading } = useRefreshed(jobsUrl(filters), fetchJobs, refresh);
  return (
    <section aria-labelledby="results-heading" className="flex flex-col gap-3">
      <h2 id="results-heading" className="text-lg font-medium">
        Results
      </h2>
      {error && (
        <p role="status" data-testid="jobs-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {error.message}
        </p>
      )}
      {data === null ? (
        loading && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading…
          </p>
        )
      ) : data.jobs.length === 0 ? (
        <p role="status" data-testid="jobs-empty" className="text-sm text-muted-foreground">
          No job matches these filters.
        </p>
      ) : (
        <JobTable jobs={data.jobs} />
      )}
      {data !== null && (filters.after !== undefined || data.next !== null) && (
        <div role="group" aria-label="Pages of jobs" className="flex flex-wrap gap-4 text-sm">
          {filters.after !== undefined && <TextLink href={jobsHash({ ...filters, after: undefined })}>First page</TextLink>}
          {data.next !== null && (
            <TextLink href={jobsHash({ ...filters, after: data.next })} data-testid="jobs-next">
              Next page
            </TextLink>
          )}
        </div>
      )}
    </section>
  );
}

function JobTable({ jobs }: { jobs: JobSummary[] }) {
  return (
    <Table data-testid="jobs-table">
      <TableCaption className="sr-only">Jobs that match the filters, newest first</TableCaption>
      <TableHeader>
        <TableRow>
          <TableHead scope="col">Id</TableHead>
          <TableHead scope="col">Name</TableHead>
          <TableHead scope="col">Queue</TableHead>
          <TableHead scope="col">State</TableHead>
          <TableHead scope="col">Attempt</TableHead>
          <TableHead scope="col">Created</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {jobs.map((job) => (
          <TableRow key={job.id} data-job-id={job.id}>
            <TableCell className="font-mono">
              <JobLink id={job.id} />
            </TableCell>
            <TableCell>{job.name}</TableCell>
            <TableCell>{job.queue}</TableCell>
            <TableCell>
              <StateBadge state={job.state} />
            </TableCell>
            <TableCell className="tabular-nums">
              {job.attempt} / {job.maxAttempts}
            </TableCell>
            <TableCell>
              <time dateTime={job.createdAt}>{formatUtc(job.createdAt)}</time>
            </TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  );
}
