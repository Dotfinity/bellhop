import { useState, type FormEvent, type ReactNode } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { ConfirmPrompt } from "@/components/confirm-prompt";
import { JobTable } from "@/components/job-table";
import { OperateNote } from "@/components/operate-note";
import { TextLink } from "@/components/text-link";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { fetchJobs, filterValue, jobsUrl, type Overview } from "@/lib/api";
import { fieldBorder } from "@/lib/field-styles";
import { formatCount, formatUtc, fromUtcInput, plural } from "@/lib/format";
import { canOperate, maxRequeuedPerRun, requeueDeadLetters, type RequeueCriteria, type Requeued } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { deadLettersHash, type DeadLetterFilters } from "@/lib/routes";
import { useAccess } from "@/lib/use-access";
import { useAction } from "@/lib/use-action";
import { useReread } from "@/lib/use-reread";

interface DeadLettersPageProps {
  overview: Overview | null;
  filters: DeadLetterFilters;
  refresh: string;
}

// The dead-lettered jobs, newest first, and the bulk requeue. The list is the jobs list in state DeadLettered.
export function DeadLettersPage({ overview, filters, refresh }: DeadLettersPageProps) {
  const [key, reread] = useReread(refresh);
  const access = useAccess();
  const filterKey = deadLettersHash({ ...filters, after: undefined });

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Dead letters</h1>
      {overview !== null && (
        <p data-state="deadLettered" className="text-sm">
          <span className="font-semibold tabular-nums" data-count={overview.counts.deadLettered}>
            {formatCount(overview.counts.deadLettered)}
          </span>{" "}
          {plural(overview.counts.deadLettered, "dead-lettered job is", "dead-lettered jobs are")} in the store.
        </p>
      )}
      <FilterForm key={filterKey} filters={filters} />
      <DeadLetterResults filters={filters} refresh={key} />
      <OperateNote access={access} />
      {canOperate(access) && <RequeueForm key={filterKey} filters={filters} onDone={reread} />}
    </>
  );
}

const textFields = [
  { key: "name", label: "Name (exact)" },
  { key: "queue", label: "Queue" },
  { key: "tag", label: "Tag" },
] as const;

function FilterForm({ filters }: { filters: DeadLetterFilters }) {
  const apply = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const next: DeadLetterFilters = {};
    for (const { key } of textFields) {
      next[key] = filterValue(key, String(form.get(key) ?? ""));
    }

    window.location.hash = deadLettersHash(next);
  };

  return (
    <form onSubmit={apply} aria-labelledby="dl-filters-heading" className="flex flex-col gap-4 rounded-xl border p-4">
      <h2 id="dl-filters-heading" className="text-lg font-medium">
        Filters
      </h2>
      <div className="grid gap-4 sm:grid-cols-3">
        {textFields.map(({ key, label }) => (
          <div key={key} className="flex flex-col gap-1.5">
            <label htmlFor={`dl-filter-${key}`} className="text-sm font-medium">
              {label}
            </label>
            <Input id={`dl-filter-${key}`} name={key} defaultValue={filters[key] ?? ""} autoComplete="off" className={fieldBorder} />
          </div>
        ))}
      </div>
      <div className="flex flex-wrap gap-3">
        <Button type="submit">Apply filters</Button>
        <Button asChild variant="outline">
          <a href={deadLettersHash()}>Clear</a>
        </Button>
      </div>
    </form>
  );
}

function DeadLetterResults({ filters, refresh }: { filters: DeadLetterFilters; refresh: string }) {
  const { data, error, loading } = useRefreshed(jobsUrl({ ...filters, state: "deadLettered" }), fetchJobs, refresh);
  return (
    <section aria-labelledby="dl-results-heading" data-testid="dead-letters" className="flex flex-col gap-3">
      <h2 id="dl-results-heading" className="text-lg font-medium">
        Dead-lettered jobs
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
          No dead-lettered job matches these filters.
        </p>
      ) : (
        <JobTable jobs={data.jobs} caption="Dead-lettered jobs that match the filters, newest first" />
      )}
      {data !== null && (filters.after !== undefined || data.next !== null) && (
        <div role="group" aria-label="Pages of dead-lettered jobs" className="flex flex-wrap gap-4 text-sm">
          {filters.after !== undefined && <TextLink href={deadLettersHash({ ...filters, after: undefined })}>First page</TextLink>}
          {data.next !== null && (
            <TextLink href={deadLettersHash({ ...filters, after: data.next })} data-testid="jobs-next">
              Next page
            </TextLink>
          )}
        </div>
      )}
    </section>
  );
}

const timeFields = [
  { key: "deadLetteredFrom", label: "Dead-lettered from (UTC)" },
  { key: "deadLetteredBefore", label: "Dead-lettered before (UTC)" },
] as const;

function describe(criteria: RequeueCriteria): string {
  const parts: string[] = [];
  if (criteria.name !== undefined) parts.push(`named ${criteria.name}`);
  if (criteria.queue !== undefined) parts.push(`in queue ${criteria.queue}`);
  if (criteria.tag !== undefined) parts.push(`tagged ${criteria.tag}`);
  if (criteria.deadLetteredFrom !== undefined) parts.push(`dead-lettered from ${formatUtc(criteria.deadLetteredFrom)}`);
  if (criteria.deadLetteredBefore !== undefined) parts.push(`dead-lettered before ${formatUtc(criteria.deadLetteredBefore)}`);
  return parts.join(", ");
}

function requeuedText(result: Requeued): ReactNode {
  const { requeued, skippedStateChanged: changed, skippedKeyHeld: held } = result;
  const sentences: string[] = [];
  if (requeued === 0 && changed === 0 && held === 0 && !result.more) {
    sentences.push("No dead-lettered job matches these criteria.");
  } else {
    sentences.push(`Requeued ${requeued} ${plural(requeued, "job", "jobs")}.`);
    if (changed > 0) {
      sentences.push(`Skipped ${changed} because ${plural(changed, "its state", "their state")} changed meanwhile.`);
    }

    if (held > 0) {
      sentences.push(`Skipped ${held} because ${plural(held, "another active job holds its unique key", "other active jobs hold their unique keys")}.`);
    }

    if (changed === 0 && held === 0) {
      sentences.push("None was skipped.");
    }
  }

  if (result.more) {
    sentences.push(`A run looks at most ${formatCount(maxRequeuedPerRun)} jobs and more may match: requeue the rest to go on.`);
  }

  return (
    <span data-requeued={requeued} data-skipped-state-changed={changed} data-skipped-key-held={held} data-more={result.more}>
      {sentences.join(" ")}
    </span>
  );
}

const noCriterionText = "Give at least one criterion: a name, queue, tag or dead-lettered time.";

// Starts from the list's filters, so the jobs listed can be requeued as they are filtered; the time range narrows
// the requeue only, since the list cannot filter on when a job was dead-lettered.
function RequeueForm({ filters, onDone }: { filters: DeadLetterFilters; onDone: () => void }) {
  const action = useAction(onDone);
  const [pending, setPending] = useState<RequeueCriteria | null>(null);
  const [missing, setMissing] = useState(false);
  // The confirmed criteria with where the last run stopped, while it stopped at the server's bound.
  const [rest, setRest] = useState<RequeueCriteria | null>(null);

  const requeue = (criteria: RequeueCriteria) =>
    void action.run(
      () => requeueDeadLetters(criteria),
      (result) => {
        setRest(result.next === null ? null : { ...criteria, after: result.next });
        return requeuedText(result);
      },
    );

  const ask = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (action.busy) {
      return;
    }

    const form = new FormData(event.currentTarget);
    const criteria: RequeueCriteria = {};
    for (const { key } of textFields) {
      criteria[key] = filterValue(key, String(form.get(key) ?? ""));
    }

    for (const { key } of timeFields) {
      const value = String(form.get(key) ?? "");
      criteria[key] = value === "" ? undefined : fromUtcInput(value);
    }

    setRest(null);
    if (Object.values(criteria).every((value) => value === undefined)) {
      setMissing(true);
      setPending(null);
      action.setConfirming(null);
      return;
    }

    setMissing(false);
    setPending(criteria);
    action.setConfirming("requeue");
  };

  const cancel = () => {
    action.setConfirming(null);
    document.getElementById("requeue-submit")?.focus();
  };

  return (
    <section aria-labelledby="requeue-heading" data-testid="requeue" className="flex flex-col gap-4 rounded-xl border p-4">
      <h2 id="requeue-heading" className="text-lg font-medium">
        Requeue in bulk
      </h2>
      <p id="requeue-help" className="text-sm">
        Requeues every dead-lettered job that matches all the criteria given: each is enqueued again with its attempt
        number reset to zero. The time range is on when the job was dead-lettered and applies to the requeue only; the
        list above is filtered by name, queue and tag. Times are read as UTC. Give at least one criterion.
      </p>
      <form onSubmit={ask} aria-labelledby="requeue-heading" aria-describedby="requeue-help" className="flex flex-col gap-4">
        <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-5">
          {textFields.map(({ key, label }) => (
            <div key={key} className="flex flex-col gap-1.5">
              <label htmlFor={`requeue-${key}`} className="text-sm font-medium">
                {label}
              </label>
              <Input id={`requeue-${key}`} name={key} defaultValue={filters[key] ?? ""} autoComplete="off" className={fieldBorder} />
            </div>
          ))}
          {timeFields.map(({ key, label }) => (
            <div key={key} className="flex flex-col gap-1.5">
              <label htmlFor={`requeue-${key}`} className="text-sm font-medium">
                {label}
              </label>
              <Input id={`requeue-${key}`} name={key} type="datetime-local" className={fieldBorder} />
            </div>
          ))}
        </div>
        <div>
          <ActionButton id="requeue-submit" type="submit" busy={action.busy} target="dead-lettered jobs">
            Requeue
          </ActionButton>
        </div>
      </form>
      {missing && (
        <p role="alert" data-testid="requeue-missing" className="text-sm text-destructive">
          {noCriterionText}
        </p>
      )}
      {action.confirming === "requeue" && pending !== null && (
        <ConfirmPrompt
          question={`Requeue every dead-lettered job ${describe(pending)}?`}
          target="requeue of dead-lettered jobs"
          busy={action.busy}
          onConfirm={() => requeue(pending)}
          onCancel={cancel}
        />
      )}
      <ActionMessageView message={action.message} ref={action.messageRef} />
      {rest !== null && action.confirming === null && (
        <div>
          <ActionButton variant="outline" busy={action.busy} target="that match the same criteria" data-testid="requeue-rest" onClick={() => requeue(rest)}>
            Requeue the rest
          </ActionButton>
        </div>
      )}
    </section>
  );
}
