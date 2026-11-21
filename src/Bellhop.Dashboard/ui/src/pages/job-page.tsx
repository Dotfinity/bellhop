import type { ReactNode } from "react";
import { JobLink } from "@/components/job-link";
import { StateBadge } from "@/components/state-badge";
import { TextLink } from "@/components/text-link";
import { Badge } from "@/components/ui/badge";
import {
  ApiError,
  fetchJob,
  isJobId,
  jobUrl,
  unknownJobText,
  type JobAttempt,
  type JobDetail,
  type JobTransition,
} from "@/lib/api";
import { detachmentNote, formatUtc, outcomeLabel, prettyJson, reasonLabel, stateLabel } from "@/lib/format";
import { useRefreshed } from "@/lib/refreshed";
import { jobsHash } from "@/lib/routes";
import { cn } from "@/lib/utils";

// One job: what it carries, how it moved between states, and each attempt to run it.
export function JobPage({ id, refresh }: { id: string; refresh: string }) {
  const valid = isJobId(id);
  const { data, error, loading } = useRefreshed(valid ? jobUrl(id) : null, fetchJob, refresh);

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
      <Parent parentId={job.parentId} />
      <Children job={job} />
      <Timeline timeline={job.timeline} />
      <Attempts attempts={job.attempts} />
      <Part id="logs" title="Captured logs" testId="job-logs">
        <Empty>No log lines were captured for this job.</Empty>
      </Part>
      <Part id="progress" title="Progress" testId="job-progress">
        <Empty>No progress was reported for this job.</Empty>
      </Part>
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

function Parent({ parentId }: { parentId: string | null }) {
  return (
    <Part id="parent" title="Parent" testId="job-parent">
      {parentId === null ? (
        <Empty>This job has no parent.</Empty>
      ) : (
        <p>
          <JobLink id={parentId} data-job-id={parentId} className="font-mono text-sm break-all" />
        </p>
      )}
    </Part>
  );
}

function Children({ job }: { job: JobDetail }) {
  return (
    <Part id="children" title="Children" testId="job-children">
      {job.children.length === 0 ? (
        <Empty>This job has no children.</Empty>
      ) : (
        <>
          <ul className="flex flex-col gap-2">
            {job.children.map((child) => (
              <li key={child.id} className="flex flex-wrap items-center gap-x-3 gap-y-1">
                <JobLink id={child.id} data-job-id={child.id} className="font-mono text-sm break-all" />
                <span className="break-all">{child.name}</span>
                <StateBadge state={child.state} />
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
    </Part>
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
