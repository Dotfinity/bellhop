import { useCallback } from "react";
import { Field } from "@/components/field";
import { JobLink } from "@/components/job-link";
import { RecurringStateBadge } from "@/components/recurring-state-badge";
import { TextLink } from "@/components/text-link";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchRecurringHistory, findRecurringJob, recurringHistoryUrl, recurringUrl, type RecurringJob } from "@/lib/api";
import {
  activeWindowText,
  formatSeconds,
  formatZoned,
  misfireText,
  occurrenceOutcomeText,
  originLabel,
  overlapText,
} from "@/lib/format";
import { useRefreshed } from "@/lib/refreshed";
import { zonedIso } from "@/lib/zones";

// A cell with nothing in it, read out as such rather than as a dash.
const none = (
  <>
    <span aria-hidden="true">—</span>
    <span className="sr-only">None</span>
  </>
);

// One recurring job: its settings and its last 50 occurrences with what each came to. Both are read again as the
// overview changes. The occurrences belong to the name, so a job that is no longer stored still shows them.
export function RecurringJobPage({ name, refresh }: { name: string; refresh: string }) {
  const find = useCallback((_: string, signal: AbortSignal) => findRecurringJob(name, signal), [name]);
  const jobs = useRefreshed(recurringUrl(undefined), find, refresh);
  const history = useRefreshed(recurringHistoryUrl(name), fetchRecurringHistory, refresh);
  const job = jobs.data?.job ?? null;
  // A job that is gone has no zone left, so its occurrences are shown in UTC.
  const zone = job === null ? "UTC" : job.timeMode === "utc" ? "UTC" : job.timeZone;

  return (
    <>
      <p className="text-sm">
        <TextLink href="#/recurring">Recurring jobs</TextLink>
      </p>
      <div className="flex flex-wrap items-center gap-2">
        <h1 className="text-2xl font-semibold tracking-tight break-all" data-testid="recurring-job-name">
          {name}
        </h1>
        {job !== null && (
          <RecurringStateBadge state={job.state} data-testid="recurring-state" />
        )}
      </div>
      {jobs.error && (
        <p role="status" data-testid="recurring-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {jobs.error.message}
        </p>
      )}
      {jobs.data === null ? (
        jobs.loading && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading…
          </p>
        )
      ) : job === null ? (
        <p role="status" data-testid="recurring-job-gone" className="rounded-md border px-4 py-3 text-sm">
          No recurring job with this name is stored, so it has no settings to show. Its occurrences are kept, so any it
          had are listed below, in UTC.
        </p>
      ) : (
        <Settings job={job} zone={zone} />
      )}
      <section aria-labelledby="occurrences-heading" data-testid="occurrences" data-loaded={history.data !== null} className="flex flex-col gap-3">
        <h2 id="occurrences-heading" className="text-lg font-medium">
          Last 50 occurrences
        </h2>
        {history.error && (
          <p role="status" data-testid="occurrence-history-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
            {history.error.message}
          </p>
        )}
        {history.data === null ? (
          history.loading && (
            <p role="status" className="text-sm text-muted-foreground">
              Loading…
            </p>
          )
        ) : history.data.occurrences.length === 0 ? (
          <p role="status" data-testid="occurrence-history-empty" className="text-sm text-muted-foreground">
            No occurrence yet.
          </p>
        ) : (
          <Table data-testid="occurrence-history">
            <TableCaption className="sr-only">
              The newest occurrences of {name}, newest first, with what each came to and how long its job's last attempt ran
            </TableCaption>
            <TableHeader>
              <TableRow>
                <TableHead scope="col">Scheduled for</TableHead>
                <TableHead scope="col">Outcome</TableHead>
                <TableHead scope="col">Job</TableHead>
                <TableHead scope="col">Duration</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {history.data.occurrences.map((occurrence) => (
                <TableRow key={occurrence.id} data-occurrence={occurrence.id} data-outcome={occurrence.outcome}>
                  <TableCell className="tabular-nums">
                    <time dateTime={occurrence.scheduledFor}>{formatZoned(zonedIso(occurrence.scheduledFor, zone), zone)}</time>
                  </TableCell>
                  <TableCell className="whitespace-normal" data-testid="occurrence-outcome">
                    {occurrenceOutcomeText(occurrence)}
                  </TableCell>
                  <TableCell className="whitespace-normal">
                    {occurrence.jobId === null ? (
                      none
                    ) : occurrence.outcome === "jobRemoved" ? (
                      // The job is gone, so a link to it would open a page that cannot find it.
                      <span className="font-mono break-all">{occurrence.jobId}</span>
                    ) : (
                      <JobLink id={occurrence.jobId} className="font-mono" />
                    )}
                  </TableCell>
                  <TableCell className="tabular-nums" data-testid="occurrence-duration">
                    {occurrence.durationSeconds !== null ? formatSeconds(occurrence.durationSeconds) : none}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </section>
    </>
  );
}

function Settings({ job, zone }: { job: RecurringJob; zone: string }) {
  return (
    <section aria-labelledby="settings-heading" className="flex flex-col gap-3 rounded-xl border p-4">
      <h2 id="settings-heading" className="text-lg font-medium">
        Settings
      </h2>
      <dl data-testid="recurring-settings" className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
        <Field term="Schedule">
          <code className="font-mono break-all" data-testid="schedule">
            {job.schedule}
          </code>{" "}
          <span className="text-muted-foreground">in</span> <span data-testid="time-zone">{zone}</span>
        </Field>
        <Field term="Job">
          <span className="break-all">{job.jobName}</span>
        </Field>
        <Field term="Origin">{originLabel(job.origin)}</Field>
        <Field term="Misfire policy">
          <span data-testid="setting-misfire">{misfireText(job.misfirePolicy, job.maxRunAllOccurrences)}</span>
        </Field>
        <Field term="Overlap policy">
          <span data-testid="setting-overlap">{overlapText(job.overlapPolicy, job.maxQueuedOccurrences)}</span>
        </Field>
        <Field term="Active window">
          <span data-testid="setting-window">{activeWindowText(job.activeFrom, job.activeUntil, zone)}</span>
        </Field>
      </dl>
    </section>
  );
}
