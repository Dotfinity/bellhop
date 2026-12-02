import { useState, type ReactNode } from "react";
import { JobLink } from "@/components/job-link";
import { ProgressBar } from "@/components/progress-bar";
import { StateBadge } from "@/components/state-badge";
import { TextLink } from "@/components/text-link";
import { Badge } from "@/components/ui/badge";
import { Input } from "@/components/ui/input";
import {
  ApiError,
  isJobId,
  unknownJobText,
  type JobAttempt,
  type JobBatch,
  type JobDetail,
  type JobLog,
  type JobLogLine,
  type JobProgress,
  type JobTransition,
} from "@/lib/api";
import {
  detachmentNote,
  formatUtc,
  formatUtcMillis,
  logLevelLabel,
  outcomeLabel,
  prettyJson,
  reasonLabel,
  stateLabel,
} from "@/lib/format";
import { fieldBorder } from "@/lib/field-styles";
import { jobsHash } from "@/lib/routes";
import { useLiveJob } from "@/lib/use-live-job";
import { cn } from "@/lib/utils";

// One job: what it carries, how it moved between states, and each attempt to run it, kept live while the page is open.
export function JobPage({ id }: { id: string }) {
  const valid = isJobId(id);
  const { job: data, error, loading } = useLiveJob(valid ? id : null);

  if (!valid || (error instanceof ApiError && error.status === 404)) {
    return <NotFound detail={valid && error ? error.message : unknownJobText} />;
  }

  return (
    <>
      {error && (
        <p role="status" data-testid="job-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {error.message}
        </p>
      )}
      {data === null ? (
        <>
          <h1 className="text-2xl font-semibold tracking-tight break-all">Job {id}</h1>
          {loading && (
            <p role="status" className="text-sm text-muted-foreground">
              Loading…
            </p>
          )}
        </>
      ) : (
        <JobContent job={data} />
      )}
    </>
  );
}

function NotFound({ detail }: { detail: string }) {
  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Job not found</h1>
      <div role="status" data-testid="job-not-found" className="flex flex-col gap-2">
        <p>{detail}</p>
        <p>
          <TextLink href={jobsHash()}>Back to the jobs list</TextLink>
        </p>
      </div>
    </>
  );
}

function JobContent({ job }: { job: JobDetail }) {
  return (
    <div data-testid="job-detail" data-job-id={job.id} className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold tracking-tight break-all">Job {job.id}</h1>
      <Summary job={job} />
      <Payload payload={job.payload} />
      <Parameters parameters={job.parameters} />
      <Trace traceId={job.traceId} traceParent={job.traceParent} />
      <Relations job={job} />
      <Timeline timeline={job.timeline} />
      <Attempts attempts={job.attempts} />
      <CapturedLog log={job.log} />
      <Progress progress={job.progress} />
    </div>
  );
}

function Part({ id, title, testId, children }: { id: string; title: string; testId?: string; children: ReactNode }) {
  return (
    <section aria-labelledby={`${id}-heading`} data-testid={testId} className="flex flex-col gap-3">
      <h2 id={`${id}-heading`} className="text-lg font-medium">
        {title}
      </h2>
      {children}
    </section>
  );
}

function Empty({ children }: { children: ReactNode }) {
  return <p className="text-sm text-muted-foreground">{children}</p>;
}

function Field({ term, children }: { term: string; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-1">
      <dt className="text-sm text-muted-foreground">{term}</dt>
      <dd className="break-words">{children}</dd>
    </div>
  );
}

function When({ at, otherwise }: { at: string | null; otherwise: string }) {
  return at === null ? <>{otherwise}</> : <time dateTime={at}>{formatUtc(at)}</time>;
}

function Summary({ job }: { job: JobDetail }) {
  return (
    <Part id="summary" title="Summary">
      <dl className="grid gap-4 rounded-xl border p-4 sm:grid-cols-2 lg:grid-cols-3">
        <Field term="Name">
          <span className="break-all">{job.name}</span>
        </Field>
        <Field term="Queue">
          <span className="break-all">{job.queue}</span>
        </Field>
        <Field term="State">
          <StateBadge state={job.state} data-testid="job-state" data-state={job.state} />
        </Field>
        <Field term="Priority">{job.priority}</Field>
        <Field term="Attempt">
          {job.attempt} / {job.maxAttempts}
        </Field>
        <Field term="Created">
          <time dateTime={job.createdAt}>{formatUtc(job.createdAt)}</time>
        </Field>
        <Field term="Scheduled for">
          <When at={job.scheduledAt} otherwise="Not scheduled" />
        </Field>
        <Field term="Retry at">
          <When at={job.retryAt} otherwise="No retry pending" />
        </Field>
        <Field term="Cancellation requested">{job.cancellationRequested ? "Yes" : "No"}</Field>
        {job.link !== null && /^https?:\/\//i.test(job.link.url) && (
          <Field term="In the application">
            <TextLink href={job.link.url} rel="noopener noreferrer" data-testid="job-link" className="break-all">
              {job.link.text}
            </TextLink>
          </Field>
        )}
      </dl>
    </Part>
  );
}

interface BlockProps {
  label: string;
  testId?: string;
  className?: string;
  children: string;
}

// A scrollable block of untrusted text, focusable so it also scrolls from the keyboard.
function Block({ label, testId, className, children }: BlockProps) {
  return (
    <pre
      tabIndex={0}
      role="region"
      aria-label={label}
      data-testid={testId}
      className={cn(
        "max-h-96 overflow-auto rounded-md border bg-muted p-3 font-mono text-xs whitespace-pre focus-visible:outline-2 focus-visible:outline-ring",
        className,
      )}
    >
      {children}
    </pre>
  );
}

function Payload({ payload }: { payload: string }) {
  return (
    <Part id="payload" title="Payload">
      <Block label="Payload" testId="job-payload">
        {prettyJson(payload)}
      </Block>
    </Part>
  );
}

function Parameters({ parameters }: { parameters: JobDetail["parameters"] }) {
  return (
    <Part id="parameters" title="Parameters" testId="job-parameters">
      {parameters.length === 0 ? (
        <Empty>This job has no parameters.</Empty>
      ) : (
        <dl className="flex flex-col gap-3 rounded-xl border p-4">
          {parameters.map((parameter) => (
            <div key={parameter.key} data-parameter-key={parameter.key} className="flex flex-col gap-1">
              <dt className="font-medium break-all">{parameter.key}</dt>
              <dd className="font-mono text-sm break-all whitespace-pre-wrap">{parameter.value}</dd>
            </div>
          ))}
        </dl>
      )}
    </Part>
  );
}

function Trace({ traceId, traceParent }: { traceId: string | null; traceParent: string | null }) {
  return (
    <Part id="trace" title="Trace">
      {traceId === null && traceParent === null ? (
        <Empty>This job carries no trace context.</Empty>
      ) : (
        <dl className="grid gap-4 rounded-xl border p-4 sm:grid-cols-2">
          {traceId !== null && (
            <Field term="Trace id">
              <span data-testid="job-trace-id" className="font-mono text-sm break-all">
                {traceId}
              </span>
            </Field>
          )}
          {traceParent !== null && (
            <Field term="traceparent">
              <span className="font-mono text-sm break-all">{traceParent}</span>
            </Field>
          )}
        </dl>
      )}
    </Part>
  );
}

// Words for the edge from the parent to this job.
const parentEdges: Record<string, string> = {
  onSuccess: "This job continues it on success",
  onFailure: "This job continues it on failure",
  onCompletion: "This job continues it on completion",
};

const batchStateLabels: Record<JobBatch["state"], string> = { open: "Open", succeeded: "Succeeded", completed: "Completed" };

const batchStateTones: Record<string, string> = {
  succeeded: "border-success/50 text-success",
  completed: "border-warning/50 text-warning",
};

// The job's direct relations in three tiers: its parent and its batch above, the job, and its children below. A batch
// is one node, however many members it has; the whole chain is walked by following the links.
function Relations({ job }: { job: JobDetail }) {
  return (
    <Part id="relations" title="Relations" testId="job-graph">
      <div className="flex flex-col">
        <div className="grid gap-4 sm:grid-cols-2">
          <RelationParent job={job} />
          <RelationBatch job={job} />
        </div>
        <Connector />
        <div className="flex flex-col gap-1 rounded-xl border-2 border-foreground/60 p-3">
          <h3 className="font-medium">This job</h3>
          <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <span className="font-mono text-sm break-all">{job.id}</span>
            <span className="break-all">{job.name}</span>
            <StateBadge state={job.state} data-state={job.state} />
          </div>
        </div>
        <Connector label="Created by this job or continuing it" />
        <RelationChildren job={job} />
      </div>
    </Part>
  );
}

// A line down to the next tier, with what the edge means in words.
function Connector({ label }: { label?: string }) {
  return (
    <div className="flex items-center gap-3 pl-6">
      <span aria-hidden="true" className="h-8 border-l-2 border-muted-foreground/60" />
      {label !== undefined && <span className="text-sm text-muted-foreground">{label}</span>}
    </div>
  );
}

function RelationNode({ testId, title, children }: { testId: string; title: string; children: ReactNode }) {
  return (
    <div data-testid={testId} className="flex flex-col gap-1 rounded-xl border p-3">
      <h3 className="font-medium">{title}</h3>
      {children}
    </div>
  );
}

function Edge({ children }: { children: ReactNode }) {
  return (
    <p className="text-sm text-muted-foreground">
      <span aria-hidden="true">↓ </span>
      {children}
    </p>
  );
}

function RelationParent({ job }: { job: JobDetail }) {
  const edge =
    (job.continuationCondition !== null ? parentEdges[job.continuationCondition] : undefined) ?? "Created this job";
  return (
    <RelationNode testId="job-parent" title="Parent">
      {job.parentId === null ? (
        <Empty>This job has no parent.</Empty>
      ) : job.parent === null ? (
        <>
          <p className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <span className="font-mono text-sm break-all">{job.parentId}</span>
            <span className="text-sm text-muted-foreground">no longer stored</span>
          </p>
          <Edge>{edge}</Edge>
        </>
      ) : (
        <>
          <p className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <JobLink id={job.parent.id} data-job-id={job.parent.id} className="font-mono text-sm break-all" />
            <span className="break-all">{job.parent.name}</span>
            <StateBadge state={job.parent.state} data-state={job.parent.state} />
          </p>
          <Edge>{edge}</Edge>
        </>
      )}
    </RelationNode>
  );
}

function RelationBatch({ job }: { job: JobDetail }) {
  const edge =
    job.continuationCondition === "onBatchSucceeded"
      ? "This job continues the batch when it succeeds"
      : job.continuationCondition === "onBatchCompleted"
        ? "This job continues the batch when it completes"
        : "This job is a member";
  return (
    <RelationNode testId="job-batch" title="Batch">
      {job.batchId === null ? (
        <Empty>This job is in no batch.</Empty>
      ) : job.batch === null ? (
        <>
          <p className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <span className="font-mono text-sm break-all">{job.batchId}</span>
            <span className="text-sm text-muted-foreground">no longer stored</span>
          </p>
          <Edge>{edge}</Edge>
        </>
      ) : (
        <>
          <p className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <span className="break-all">{job.batch.name}</span>
            <Badge
              variant="outline"
              data-batch-state={job.batch.state}
              className={batchStateTones[job.batch.state]}
            >
              {batchStateLabels[job.batch.state] ?? job.batch.state}
            </Badge>
            <span className="text-sm text-muted-foreground tabular-nums">
              {job.batch.memberCount} {job.batch.memberCount === 1 ? "member" : "members"}
            </span>
          </p>
          <p className="font-mono text-sm break-all text-muted-foreground">{job.batch.id}</p>
          <Edge>{edge}</Edge>
        </>
      )}
    </RelationNode>
  );
}

function RelationChildren({ job }: { job: JobDetail }) {
  return (
    <RelationNode testId="job-children" title="Children">
      {job.children.length === 0 ? (
        <Empty>This job has no children.</Empty>
      ) : (
        <>
          <ul className="flex flex-col gap-2">
            {job.children.map((child) => (
              <li key={child.id} className="flex flex-wrap items-center gap-x-3 gap-y-1">
                <JobLink id={child.id} data-job-id={child.id} className="font-mono text-sm break-all" />
                <span className="break-all">{child.name}</span>
                <StateBadge state={child.state} data-state={child.state} />
              </li>
            ))}
          </ul>
          {job.moreChildren && (
            <p>
              <TextLink href={jobsHash({ parent: job.id })}>All children</TextLink>
            </p>
          )}
        </>
      )}
    </RelationNode>
  );
}

function Arrow() {
  return (
    <>
      <span aria-hidden="true"> → </span>
      <span className="sr-only"> to </span>
    </>
  );
}

function Timeline({ timeline }: { timeline: JobTransition[] }) {
  return (
    <Part id="timeline" title="State timeline">
      <ol data-testid="job-timeline" className="flex flex-col gap-2 border-l-2 pl-4">
        {timeline.map((change, index) => (
          <li key={index} data-to={change.to} data-reason={change.reason} className="flex flex-col gap-0.5">
            <span className="font-medium">
              {change.from === null ? "Created" : stateLabel(change.from)}
              <Arrow />
              {stateLabel(change.to)}
            </span>
            <span className="text-sm text-muted-foreground">
              <time dateTime={change.at}>{formatUtc(change.at)}</time> · {reasonLabel(change.reason)} · on node{" "}
              <span className="break-all">{change.node}</span>
            </span>
          </li>
        ))}
      </ol>
    </Part>
  );
}

const outcomeTones: Record<string, string> = {
  succeeded: "border-success/50 text-success",
  failed: "border-destructive/50 text-destructive",
  timedOut: "border-destructive/50 text-destructive",
  interrupted: "border-dashed border-warning text-warning",
  releasedAtShutdown: "border-dashed",
};

function Attempts({ attempts }: { attempts: JobAttempt[] }) {
  return (
    <Part id="attempts" title="Attempts" testId="job-attempts">
      {attempts.length === 0 ? (
        <Empty>No attempt has run yet.</Empty>
      ) : (
        <ol className="flex flex-col gap-3">
          {attempts.map((attempt) => (
            <Attempt key={attempt.number} attempt={attempt} />
          ))}
        </ol>
      )}
    </Part>
  );
}

function Attempt({ attempt }: { attempt: JobAttempt }) {
  const interrupted = attempt.outcome === "interrupted";
  return (
    <li
      data-outcome={attempt.outcome}
      data-attempt={attempt.number}
      className={cn("flex flex-col gap-3 rounded-xl border p-4", interrupted && "border-l-4 border-dashed border-warning")}
    >
      <div className="flex flex-wrap items-center gap-3">
        <h3 className="font-medium">Attempt {attempt.number}</h3>
        <Badge variant="outline" className={outcomeTones[attempt.outcome]}>
          {outcomeLabel(attempt.outcome)}
        </Badge>
      </div>
      <dl className="grid gap-3 sm:grid-cols-3">
        <Field term="Node">
          <span className="break-all">{attempt.node}</span>
        </Field>
        <Field term="Started">
          <When at={attempt.startedAt} otherwise="Not recorded" />
        </Field>
        <Field term="Ended">
          <When at={attempt.endedAt} otherwise={attempt.outcome === "running" ? "Still running" : "Not recorded"} />
        </Field>
        {attempt.reason !== null && <Field term="Reason">{reasonLabel(attempt.reason)}</Field>}
      </dl>
      {attempt.detachment !== null && (
        <p className="text-sm" data-detachment={attempt.detachment}>
          {detachmentNote(attempt.detachment)}
        </p>
      )}
      {attempt.failure !== null && (
        <div data-testid="attempt-failure" className="flex flex-col gap-2 rounded-md border border-destructive/50 p-3">
          <p className="font-mono text-sm font-medium break-all">{attempt.failure.exceptionType}</p>
          <p className="text-sm break-words whitespace-pre-wrap">{attempt.failure.message}</p>
          {attempt.failure.stackTrace !== "" && (
            <details>
              <summary className="cursor-pointer rounded-sm text-sm font-medium focus-visible:outline-2 focus-visible:outline-ring">
                Stack trace
              </summary>
              <Block label={`Stack trace of attempt ${attempt.number}`} className="mt-2">
                {attempt.failure.stackTrace}
              </Block>
            </details>
          )}
        </div>
      )}
    </li>
  );
}

const levelTones: Record<string, { badge: string; line: string }> = {
  warning: { badge: "border-warning/50 text-warning", line: "border-l-warning" },
  error: { badge: "border-destructive/50 text-destructive", line: "border-l-destructive" },
  critical: { badge: "border-destructive bg-destructive/10 font-semibold text-destructive", line: "border-l-destructive" },
};

// Runs of consecutive lines written by one attempt, in the order the log keeps them.
function byAttempt(lines: JobLogLine[]): { attempt: number; lines: JobLogLine[] }[] {
  const runs: { attempt: number; lines: JobLogLine[] }[] = [];
  for (const line of lines) {
    const last = runs.at(-1);
    if (last !== undefined && last.attempt === line.attempt) {
      last.lines.push(line);
    } else {
      runs.push({ attempt: line.attempt, lines: [line] });
    }
  }

  return runs;
}

// Every text a line shows, as the search reads it.
function searchedTexts(line: JobLogLine): string[] {
  const texts = [line.message, line.category];
  for (const property of line.properties) {
    texts.push(property.key);
    if (property.value !== null) {
      texts.push(property.value);
    }
  }

  if (line.exception !== null) {
    texts.push(line.exception);
  }

  return texts;
}

function searchStatus(search: string, found: number, total: number): string {
  if (found === 0) {
    return `No line contains “${search}”.`;
  }

  return `${found} of ${total} ${total === 1 ? "line" : "lines"} ${total === 1 ? "contains" : "contain"} “${search}”.`;
}

// The page holds every captured line, masked by the server, so the search runs here over all of them, without case.
function CapturedLog({ log }: { log: JobLog }) {
  const [search, setSearch] = useState("");
  const wanted = search.toLowerCase();
  const shown =
    wanted === ""
      ? log.lines
      : log.lines.filter((line) => searchedTexts(line).some((text) => text.toLowerCase().includes(wanted)));
  return (
    <Part id="logs" title="Captured logs" testId="job-logs">
      {log.lines.length === 0 && !log.truncated ? (
        <Empty>No log lines were captured for this job.</Empty>
      ) : (
        <div className="flex flex-col gap-4">
          {log.lines.length > 0 && (
            <div className="flex flex-col gap-1.5">
              <label htmlFor="job-log-search" className="text-sm font-medium">
                Search the log
              </label>
              <Input
                id="job-log-search"
                type="search"
                data-testid="job-log-search"
                value={search}
                onChange={(event) => setSearch(event.target.value)}
                autoComplete="off"
                className={cn("max-w-md", fieldBorder)}
              />
              <p role="status" data-testid="job-log-search-status" className="text-sm text-muted-foreground">
                {wanted === "" ? "" : searchStatus(search, shown.length, log.lines.length)}
              </p>
            </div>
          )}
          {byAttempt(shown).map((run, index) => (
            <div key={index} data-attempt={run.attempt} className="flex flex-col gap-2">
              <h3 className="font-medium">Attempt {run.attempt}</h3>
              <ol className="flex flex-col rounded-xl border">
                {run.lines.map((line, lineIndex) => (
                  <LogLine key={lineIndex} line={line} />
                ))}
              </ol>
            </div>
          ))}
          {log.truncated && (
            <p
              role="note"
              data-testid="job-log-truncated"
              className="rounded-md border border-dashed border-warning bg-warning-surface px-3 py-2 text-sm font-medium"
            >
              The log was cut here: later lines were not kept, because it reached its size limit or they could not be stored.
            </p>
          )}
        </div>
      )}
    </Part>
  );
}

// Every text here was written by the application, so it is shown as text, never as markup.
function LogLine({ line }: { line: JobLogLine }) {
  const tone = levelTones[line.level];
  return (
    <li
      data-testid="job-log-line"
      data-level={line.level}
      data-attempt={line.attempt}
      className={cn("flex flex-col gap-1.5 border-b border-l-4 border-l-transparent px-3 py-2 last:border-b-0", tone?.line)}
    >
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
        <time dateTime={line.at} className="font-mono text-xs text-muted-foreground">
          {formatUtcMillis(line.at)}
        </time>
        <Badge variant="outline" className={tone?.badge}>
          {logLevelLabel(line.level)}
        </Badge>
        <span className="font-mono text-xs break-all text-muted-foreground">{line.category}</span>
      </div>
      <p className="font-mono text-sm break-words whitespace-pre-wrap">{line.message}</p>
      {line.properties.length > 0 && (
        <ul aria-label="Properties" className="flex flex-wrap gap-x-4 gap-y-1 font-mono text-xs text-muted-foreground">
          {line.properties.map((property, index) => (
            <li key={index} className="break-all">
              {property.key}={property.value === null ? <span className="italic">null</span> : property.value}
            </li>
          ))}
        </ul>
      )}
      {line.exception !== null && (
        <details>
          <summary className="cursor-pointer rounded-sm text-sm font-medium focus-visible:outline-2 focus-visible:outline-ring">
            Exception
          </summary>
          <Block label={`Exception logged at ${formatUtcMillis(line.at)}`} className="mt-2">
            {line.exception}
          </Block>
        </details>
      )}
    </li>
  );
}

function Progress({ progress }: { progress: JobProgress | null }) {
  return (
    <Part id="progress" title="Progress" testId="job-progress">
      {progress === null ? (
        <Empty>No progress was reported for this job.</Empty>
      ) : (
        <div className="flex flex-col gap-2 rounded-xl border p-4">
          <ProgressBar fraction={progress.fraction} testId="job-progress-bar" labelledBy="progress-heading" />
          {progress.message !== null && progress.message !== "" && (
            <p data-testid="job-progress-message" className="break-words whitespace-pre-wrap">
              {progress.message}
            </p>
          )}
          <p className="text-sm text-muted-foreground">
            Reported at <time dateTime={progress.reportedAt}>{formatUtc(progress.reportedAt)}</time> during attempt{" "}
            {progress.attempt}
          </p>
        </div>
      )}
    </Part>
  );
}
