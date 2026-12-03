import { useEffect, useId, useRef, useState, type FormEvent, type ReactNode } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { ConfirmPrompt } from "@/components/confirm-prompt";
import { Field } from "@/components/field";
import { JobLink } from "@/components/job-link";
import { LeftNotice } from "@/components/left-notice";
import { OperateNote } from "@/components/operate-note";
import { RecurringStateBadge } from "@/components/recurring-state-badge";
import { SchedulePreview } from "@/components/schedule-preview";
import { TextLink } from "@/components/text-link";
import { Input } from "@/components/ui/input";
import { fetchRecurring, recurringUrl, type RecurringJob, type RecurringOutcome, type TimeMode } from "@/lib/api";
import { fieldBorder, selectClass } from "@/lib/field-styles";
import {
  activeWindowText,
  formatUtc,
  formatZoned,
  misfireText,
  originLabel,
  outcomeKindLabel,
  overlapText,
  skipReasonText,
} from "@/lib/format";
import { canOperate, editRecurring, pauseRecurring, resumeRecurring, triggerRecurring, type Triggered } from "@/lib/operate";
import { useAccess } from "@/lib/use-access";
import { type Action, type ActionMessage, useAction } from "@/lib/use-action";
import { useLastAction } from "@/lib/use-last-action";
import { useReread } from "@/lib/use-reread";
import { useRefreshed } from "@/lib/refreshed";
import { recurringHash, recurringJobHash } from "@/lib/routes";
import { cn } from "@/lib/utils";

// The recurring jobs in the store, a page at a time in name order, with their next runs in each job's own time zone,
// the last outcome, and the trigger, pause, resume and edit actions.
export function RecurringPage({ after, refresh }: { after: string | undefined; refresh: string }) {
  const [key, reread] = useReread(refresh);
  const access = useAccess();
  const { data, error, loading } = useRefreshed(recurringUrl(after), fetchRecurring, key);
  const operate = canOperate(access);
  const [last, done] = useLastAction(reread);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Recurring jobs</h1>
      <OperateNote access={access} />
      <LeftNotice last={last} listed={(name) => data === null || data.jobs.some((job) => job.name === name)} leftText={(name) => `${name} is no longer stored.`} />
      {error && (
        <p role="status" data-testid="recurring-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {error.message}
        </p>
      )}
      {data === null ? (
        loading && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading…
          </p>
        )
      ) : (
        <>
          {data.jobs.length === 0 ? (
            <p role="status" data-testid="recurring-empty" className="text-sm text-muted-foreground">
              {after === undefined ? "No recurring job is stored." : "No more recurring jobs follow."}
            </p>
          ) : (
            <ul data-testid="recurring-list" className="flex flex-col gap-4">
              {data.jobs.map((job) => (
                <RecurringItem key={job.name} job={job} operate={operate} onDone={done(job.name)} />
              ))}
            </ul>
          )}
          {(after !== undefined || data.next !== null) && (
            <div role="group" aria-label="Pages of recurring jobs" className="flex flex-wrap gap-4 text-sm">
              {after !== undefined && <TextLink href={recurringHash()}>First page</TextLink>}
              {data.next !== null && (
                <TextLink href={recurringHash(data.next)} data-testid="recurring-next">
                  Next page
                </TextLink>
              )}
            </div>
          )}
        </>
      )}
    </>
  );
}

function RecurringItem({ job, operate, onDone }: { job: RecurringJob; operate: boolean; onDone: (message: ActionMessage) => void }) {
  const action = useAction(onDone);
  const [editing, setEditing] = useState(false);
  const toggle = useRef<HTMLButtonElement>(null);
  const edit = useRef<HTMLButtonElement>(null);
  const id = useId();
  const zone = job.timeMode === "utc" ? "UTC" : job.timeZone;
  const orphaned = job.state === "orphaned";

  const cancelConfirm = () => {
    action.setConfirming(null);
    toggle.current?.focus();
  };

  const closeEdit = () => {
    setEditing(false);
    edit.current?.focus();
  };

  return (
    <li data-recurring={job.name} data-recurring-state={job.state}>
      <article aria-labelledby={`${id}-name`} className="flex flex-col gap-4 rounded-xl border p-4">
        <div className="flex flex-wrap items-center gap-2">
          <h2 id={`${id}-name`} className="text-lg font-medium break-all">
            <TextLink href={recurringJobHash(job.name)} data-testid="recurring-job-link">
              {job.name}
            </TextLink>
          </h2>
          <RecurringStateBadge state={job.state} data-testid="recurring-state" />
        </div>
        <dl className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
          <Field term="Origin">{originLabel(job.origin)}</Field>
          <Field term="Job">
            <span className="break-all">{job.jobName}</span>
          </Field>
          <Field term="Schedule">
            <code className="font-mono break-all" data-testid="schedule">
              {job.schedule}
            </code>{" "}
            <span className="text-muted-foreground">in</span> <span data-testid="time-zone">{zone}</span>
          </Field>
          <Field term="Next runs" wide>
            <NextRuns job={job} zone={zone} />
          </Field>
          <Field term="Last outcome">
            <LastOutcome outcome={job.lastOutcome} />
          </Field>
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
        {job.state === "paused" && (
          <p data-testid="state-note" className="text-sm">
            Paused: it makes none of these runs until it is resumed.
          </p>
        )}
        {orphaned && (
          <p data-testid="state-note" className="text-sm">
            Orphaned: no running worker node declares it, so it makes no run on schedule until one does. Until then it
            cannot be paused, resumed or edited.
          </p>
        )}
        {operate && (
          <div className="flex flex-col gap-3">
            <div role="group" aria-label={`Actions for ${job.name}`} className="flex flex-wrap gap-2">
              <ActionButton
                variant="outline"
                size="sm"
                busy={action.busy}
                target={job.name}
                onClick={() => void action.run(() => triggerRecurring(job.name), triggeredText)}
              >
                Trigger now
              </ActionButton>
              {!orphaned && (
                <ActionButton
                  ref={toggle}
                  variant="outline"
                  size="sm"
                  busy={action.busy}
                  target={job.name}
                  aria-expanded={job.state === "active" ? action.confirming === "pause" : undefined}
                  onClick={() =>
                    job.state === "active"
                      ? action.setConfirming("pause")
                      : void action.run(
                          () => resumeRecurring(job.name),
                          (r) => (r.changed ? "Resumed." : "Already active."),
                        )
                  }
                >
                  {job.state === "active" ? "Pause" : "Resume"}
                </ActionButton>
              )}
              {!orphaned && (
                <ActionButton
                  ref={edit}
                  variant="outline"
                  size="sm"
                  busy={action.busy}
                  target={job.name}
                  aria-expanded={editing}
                  aria-controls={editing ? `${id}-edit` : undefined}
                  onClick={() => (editing ? closeEdit() : setEditing(true))}
                >
                  Edit
                </ActionButton>
              )}
            </div>
            {action.confirming === "pause" && job.state === "active" && (
              <ConfirmPrompt
                question={
                  <>
                    Pause <strong className="break-all">{job.name}</strong>? It makes no run on schedule until it is
                    resumed, and its waiting occurrences are recorded as skipped.
                  </>
                }
                target={`pause of ${job.name}`}
                busy={action.busy}
                onConfirm={() =>
                  void action.run(
                    () => pauseRecurring(job.name),
                    (r) => (r.changed ? "Paused." : "Already paused."),
                  )
                }
                onCancel={cancelConfirm}
              />
            )}
            {editing && !orphaned && <EditForm id={`${id}-edit`} job={job} action={action} onClose={closeEdit} onSaved={() => setEditing(false)} />}
          </div>
        )}
        <ActionMessageView message={action.message} ref={action.messageRef} />
      </article>
    </li>
  );
}

function NextRuns({ job, zone }: { job: RecurringJob; zone: string }) {
  if (job.nextRunsProblem !== null) {
    return (
      <span data-testid="next-runs-problem" className="text-destructive">
        {job.nextRunsProblem}
      </span>
    );
  }

  if (job.nextRuns.length === 0) {
    return <span data-testid="next-runs-none">The schedule has no further run.</span>;
  }

  return (
    <ol data-testid="next-runs" className="flex flex-col gap-0.5 tabular-nums">
      {job.nextRuns.map((run) => (
        <li key={run}>
          <time dateTime={run}>{formatZoned(run, zone)}</time>
        </li>
      ))}
    </ol>
  );
}

function LastOutcome({ outcome }: { outcome: RecurringOutcome | null }) {
  if (outcome === null) {
    return <span data-testid="last-outcome-none">No outcome yet</span>;
  }

  return (
    <span data-testid="last-outcome" data-outcome={outcome.kind} className="flex flex-col gap-0.5">
      <span>
        <span className="font-medium">{outcomeKindLabel(outcome.kind)}</span>, for the run scheduled for{" "}
        <time dateTime={outcome.scheduledFor}>{formatUtc(outcome.scheduledFor)}</time>
      </span>
      {outcome.jobId !== null && (
        <span>
          Job <JobLink id={outcome.jobId} className="font-mono" />
        </span>
      )}
      {outcome.skipReason !== null && <span>Skipped because {skipReasonText(outcome.skipReason)}.</span>}
    </span>
  );
}

function triggeredText({ occurrence }: Triggered): ReactNode {
  switch (occurrence.state) {
    case "started":
      return occurrence.jobId === null ? (
        `Triggered: occurrence ${occurrence.id} started.`
      ) : (
        <>
          Triggered: occurrence {occurrence.id} started as job <JobLink id={occurrence.jobId} className="font-mono" />.
        </>
      );
    case "waiting":
      return `Triggered: occurrence ${occurrence.id} is waiting for the earlier occurrences to finish, as the overlap policy says.`;
    default:
      return `Triggered, but occurrence ${occurrence.id} was skipped because ${skipReasonText(occurrence.skipReason ?? "")}.`;
  }
}

function notEditableText(job: RecurringJob): string | null {
  if (job.editable) {
    return null;
  }

  return job.origin === "configuration"
    ? "This job is defined in configuration, so an edit from the dashboard is refused; change it in the configuration."
    : "This job is defined in code, so an edit is refused unless it is marked AllowRuntimeOverride.";
}

interface EditFormProps {
  id: string;
  job: RecurringJob;
  action: Action;
  onClose: () => void;
  onSaved: () => void;
}

// Changes the schedule, time mode and time zone only; the payload and every policy are kept as stored. The server
// checks the schedule and zone, and its explanation is shown as it gave it.
function EditForm({ id, job, action, onClose, onSaved }: EditFormProps) {
  const [schedule, setSchedule] = useState(job.schedule);
  const [timeMode, setTimeMode] = useState<TimeMode>(job.timeMode);
  const [timeZone, setTimeZone] = useState(job.timeMode === "local" ? job.timeZone : "");
  const first = useRef<HTMLInputElement>(null);
  useEffect(() => first.current?.focus(), []);
  const note = notEditableText(job);
  const chosenZone = timeMode === "local" && timeZone.trim() !== "" ? timeZone.trim() : null;

  const save = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    void action.run(
      () => editRecurring(job.name, schedule.trim(), timeMode, chosenZone),
      (r) => (r.changed ? "Saved." : "Unchanged: the job already has this schedule and time zone."),
      (saved) => saved && onSaved(),
    );
  };

  return (
    <form id={id} onSubmit={save} aria-label={`Edit the schedule of ${job.name}`} data-testid="edit-form" className="flex flex-col gap-4 rounded-md border border-muted-foreground/70 p-3">
      {note !== null && (
        <p data-testid="not-editable" className="text-sm">
          {note}
        </p>
      )}
      <div className="grid gap-4 sm:grid-cols-3">
        <div className="flex flex-col gap-1.5">
          <label htmlFor={`${id}-schedule`} className="text-sm font-medium">
            Schedule
          </label>
          <Input
            ref={first}
            id={`${id}-schedule`}
            name="schedule"
            value={schedule}
            onChange={(e) => setSchedule(e.target.value)}
            autoComplete="off"
            spellCheck={false}
            className={cn("font-mono", fieldBorder)}
          />
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={`${id}-mode`} className="text-sm font-medium">
            Time mode
          </label>
          <select id={`${id}-mode`} name="timeMode" value={timeMode} onChange={(e) => setTimeMode(e.target.value as TimeMode)} className={cn(selectClass, fieldBorder)}>
            <option value="utc">UTC</option>
            <option value="local">Local time in a time zone</option>
          </select>
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={`${id}-zone`} className="text-sm font-medium">
            Time zone
          </label>
          <Input
            id={`${id}-zone`}
            name="timeZone"
            value={timeZone}
            onChange={(e) => setTimeZone(e.target.value)}
            disabled={timeMode === "utc"}
            aria-describedby={`${id}-zone-hint`}
            autoComplete="off"
            spellCheck={false}
            className={fieldBorder}
          />
          <p id={`${id}-zone-hint`} className="text-sm text-muted-foreground">
            {timeMode === "utc" ? "UTC mode runs in UTC." : "An IANA id, such as Europe/Sofia."}
          </p>
        </div>
      </div>
      <SchedulePreview schedule={schedule} timeMode={timeMode} timeZone={chosenZone} name={job.name} />
      <div className="flex flex-wrap gap-2">
        <ActionButton type="submit" size="sm" busy={action.busy} target={`the schedule of ${job.name}`}>
          Save
        </ActionButton>
        <ActionButton variant="outline" size="sm" busy={action.busy} target={`the edit of ${job.name}`} onClick={onClose}>
          Cancel
        </ActionButton>
      </div>
    </form>
  );
}
