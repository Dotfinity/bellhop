import { useEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { JobLink } from "@/components/job-link";
import { LaunchEditor } from "@/components/launch-editor";
import { OperateNote } from "@/components/operate-note";
import { SchedulePreview } from "@/components/schedule-preview";
import { SchemaField, ZoneSelect } from "@/components/schema-field";
import { TextLink } from "@/components/text-link";
import { Input } from "@/components/ui/input";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchLaunches, fetchLaunchJobTypes, launchesUrl, launchUrl, type LaunchJobType, type TimeMode } from "@/lib/api";
import { fieldBorder, selectClass } from "@/lib/field-styles";
import { formatUtc } from "@/lib/format";
import { ActionError, canOperate, launchJob, type FieldErrors, type Launched, type LaunchMode } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { buildPayload, describeRoot, type Draft } from "@/lib/schema-form";
import { useAccess } from "@/lib/use-access";
import { useAction } from "@/lib/use-action";
import { useReread } from "@/lib/use-reread";
import { cn } from "@/lib/utils";
import { browserZone } from "@/lib/zones";

// The launch page: a job type, its payload from a form generated from the type's schema (or the application's own
// editor), and how to launch it; then the recent launches. The job types are read once; the recent launches on entry
// and after each launch, not as the overview changes. A payload's values live in this page's state only: never in the
// URL, the browser's storage or its console.
export function LaunchPage() {
  const [key, reread] = useReread("");
  const access = useAccess();
  const types = useRefreshed(launchUrl, fetchLaunchJobTypes, "");
  const launches = useRefreshed(launchesUrl, fetchLaunches, key);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Launch a job</h1>
      <div id="launch-operate-note">
        <OperateNote access={access} />
      </div>
      {types.error && (
        <p role="status" data-testid="launch-types-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {types.error.message}
        </p>
      )}
      <section aria-labelledby="launch-heading" data-testid="launch" data-loaded={types.data !== null} className="flex flex-col gap-4 rounded-xl border p-4">
        <h2 id="launch-heading" className="text-lg font-medium">
          Job
        </h2>
        {types.data === null ? (
          types.loading && (
            <p role="status" className="text-sm text-muted-foreground">
              Loading…
            </p>
          )
        ) : types.data.jobTypes.length === 0 ? (
          <p role="status" data-testid="launch-no-types" className="text-sm">
            This node registers no job type, so there is nothing to launch. Register job types with AddBellhop on the node
            that serves the dashboard.
          </p>
        ) : (
          <LaunchForm types={types.data.jobTypes} operate={canOperate(access)} known={access !== null} onLaunched={reread} />
        )}
      </section>
      <section aria-labelledby="launches-heading" data-testid="launches" className="flex flex-col gap-3">
        <h2 id="launches-heading" className="text-lg font-medium">
          Recent launches
        </h2>
        {launches.error && (
          <p role="status" data-testid="launches-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
            {launches.error.message}
          </p>
        )}
        {launches.data === null ? (
          launches.loading && (
            <p role="status" className="text-sm text-muted-foreground">
              Loading…
            </p>
          )
        ) : launches.data.launches.length === 0 ? (
          <p role="status" data-testid="launches-empty" className="text-sm text-muted-foreground">
            No launch is recorded.
          </p>
        ) : (
          <Table data-testid="launches-table">
            <TableCaption className="sr-only">The newest launches, newest first, with who launched which job and when</TableCaption>
            <TableHeader>
              <TableRow>
                <TableHead scope="col">When</TableHead>
                <TableHead scope="col">Launched by</TableHead>
                <TableHead scope="col">Mode</TableHead>
                <TableHead scope="col">Job type</TableHead>
                <TableHead scope="col">Created</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {launches.data.launches.map((launch) => (
                <TableRow key={launch.id} data-launch-id={launch.id} data-launch-kind={launch.kind}>
                  <TableCell className="tabular-nums">
                    <time dateTime={launch.launchedAt}>{formatUtc(launch.launchedAt)}</time>
                  </TableCell>
                  <TableCell className="break-all whitespace-normal" data-testid="launched-by">
                    {launch.launchedBy}
                  </TableCell>
                  <TableCell>{modeLabels[launch.kind] ?? launch.kind}</TableCell>
                  <TableCell className="break-all whitespace-normal">{launch.jobName}</TableCell>
                  <TableCell className="break-all whitespace-normal" data-testid="launch-created">
                    {launch.jobId !== null ? (
                      <>
                        Job <JobLink id={launch.jobId} className="font-mono" />
                      </>
                    ) : launch.recurringJobName !== null ? (
                      <>
                        Recurring job <TextLink href="#/recurring">{launch.recurringJobName}</TextLink>
                      </>
                    ) : null}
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

type ModeName = LaunchMode["mode"];

const modeLabels: Record<string, string> = {
  now: "Run now",
  schedule: "Schedule for",
  recurring: "Make recurring",
};

function launchedText(result: Launched): ReactNode {
  const created =
    result.jobId !== null ? (
      <>
        Launched: job <JobLink id={result.jobId} className="font-mono" /> is {result.kind === "schedule" ? "scheduled" : "enqueued"}.
      </>
    ) : (
      <>
        Launched: recurring job <span className="break-all">{result.recurringJobName}</span> is added; it is on the{" "}
        <TextLink href="#/recurring">recurring jobs page</TextLink>.
      </>
    );
  return (
    <span data-testid="launch-result" data-launch-kind={result.kind}>
      {created}
      {!result.recorded && (
        <span data-testid="launch-not-recorded">
          {" "}
          It was launched, but not recorded in recent launches; see the server's log.
        </span>
      )}
    </span>
  );
}

interface LaunchFormProps {
  types: LaunchJobType[];
  operate: boolean;
  // Whether the session's access is known yet; until then nothing is launched and no editor is mounted.
  known: boolean;
  onLaunched: () => void;
}

function LaunchForm({ types, operate, known, onLaunched }: LaunchFormProps) {
  const action = useAction(onLaunched);
  const [typeName, setTypeName] = useState(types[0].name);
  const type = types.find((t) => t.name === typeName) ?? types[0];
  // Each type's drafts and editor value are kept while the page is open, so switching types and back, or launching
  // again, loses nothing.
  const [drafts, setDrafts] = useState<Record<string, Draft>>({});
  const [editorValues, setEditorValues] = useState<Record<string, unknown>>({});
  const [failedEditors, setFailedEditors] = useState<ReadonlySet<string>>(new Set());
  const [errors, setErrors] = useState<FieldErrors>({});
  const [mode, setMode] = useState<ModeName>("now");
  const [date, setDate] = useState("");
  const [time, setTime] = useState("");
  const [zone, setZone] = useState(browserZone);
  const [name, setName] = useState("");
  const [schedule, setSchedule] = useState("");
  const [timeMode, setTimeMode] = useState<TimeMode>("utc");
  const [recurringZone, setRecurringZone] = useState(browserZone);
  const [modeErrors, setModeErrors] = useState<Record<string, string>>({});
  const summary = useRef<HTMLDivElement>(null);
  // Counts the sends the page refused, so the error summary takes focus once it has rendered.
  const [refused, setRefused] = useState(0);
  useEffect(() => {
    if (refused > 0) {
      summary.current?.focus();
    }
  }, [refused]);
  const root = useMemo(() => describeRoot(type.schema), [type.schema]);

  const editing = type.editor !== null && !failedEditors.has(type.editor);
  const blocked = !operate;

  const chooseType = (next: string) => {
    setTypeName(next);
    setErrors({});
  };

  const modeBody = (): LaunchMode | null => {
    const problems: Record<string, string> = {};
    let body: LaunchMode;
    switch (mode) {
      case "schedule":
        if (date === "") {
          problems.date = "Give the date to run the job on.";
        }

        if (time === "") {
          problems.time = "Give the time of day to run the job at.";
        }

        body = { mode, date, time, timeZone: zone };
        break;
      case "recurring":
        if (name.trim() === "") {
          problems.name = "Give the recurring job a name.";
        }

        if (schedule.trim() === "") {
          problems.schedule = "Give a schedule: a cron expression, or @every and an interval.";
        }

        body = { mode, name: name.trim(), schedule: schedule.trim(), timeMode, timeZone: timeMode === "local" ? recurringZone : null };
        break;
      default:
        body = { mode: "now" };
    }

    setModeErrors(problems);
    return Object.keys(problems).length > 0 ? null : body;
  };

  const submit = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (blocked || !known || action.busy) {
      return;
    }

    const body = modeBody();
    let payload: unknown;
    let found: FieldErrors = {};
    if (editing) {
      payload = editorValues[type.name] ?? {};
    } else {
      const built = buildPayload(root, drafts[type.name], type.schema);
      payload = built.payload;
      found = built.errors;
    }

    setErrors(found);
    if (Object.keys(found).length > 0) {
      setRefused((n) => n + 1);
      return;
    }

    if (body === null) {
      return;
    }

    const jobName = type.name;
    void action.run(async () => {
      try {
        return await launchJob(jobName, payload, body);
      } catch (caught) {
        if (caught instanceof ActionError && caught.errors !== null) {
          setErrors(caught.errors);
        }

        throw caught;
      }
    }, launchedText);
  };

  const errorList = Object.entries(errors);
  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-col gap-1.5">
        <label htmlFor="launch-job-type" className="text-sm font-medium">
          Job type
        </label>
        <select
          id="launch-job-type"
          data-testid="launch-job-type"
          value={type.name}
          onChange={(e) => chooseType(e.target.value)}
          className={cn(selectClass, fieldBorder, "font-mono sm:max-w-md")}
        >
          {types.map((t) => (
            <option key={t.name} value={t.name}>
              {t.name}
            </option>
          ))}
        </select>
      </div>
      {type.editor !== null && failedEditors.has(type.editor) && (
        <p role="alert" data-testid="editor-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          The editor registered for this job type could not be loaded, so the form generated from its payload is shown
          instead.
        </p>
      )}
      {errorList.length > 0 && (
        <div ref={summary} tabIndex={-1} data-testid="launch-errors" aria-labelledby="launch-errors-heading" role="group" className="flex flex-col gap-1 rounded-md border border-destructive/50 px-4 py-3 text-sm focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring">
          <h3 id="launch-errors-heading" className="font-medium text-destructive">
            The payload has {errorList.length === 1 ? "an error" : "errors"}; nothing was launched.
          </h3>
          <ul className="list-disc pl-5">
            {errorList.map(([path, messages]) => (
              <li key={path} data-error-path={path}>
                {path === "" ? "The payload" : <code className="font-mono break-all">{path}</code>}: {messages.join(" ")}
              </li>
            ))}
          </ul>
        </div>
      )}
      {editing && known && type.editor !== null && (
        <LaunchEditor
          key={type.name}
          module={type.editor}
          jobName={type.name}
          schema={type.schema}
          value={editorValues[type.name] ?? {}}
          onChange={(value) => setEditorValues((values) => ({ ...values, [type.name]: value }))}
          disabled={blocked}
          onFailed={() => setFailedEditors((failed) => new Set([...failed, type.editor ?? ""]))}
        />
      )}
      <form onSubmit={submit} noValidate autoComplete="off" aria-labelledby="launch-heading" data-testid="launch-form" className="flex flex-col gap-4">
        {!editing && (
          <SchemaField
            key={type.name}
            field={root}
            root={type.schema ?? {}}
            draft={drafts[type.name]}
            onChange={(draft) => setDrafts((all) => ({ ...all, [type.name]: draft }))}
            path=""
            label="Payload"
            required={false}
            errors={errors}
          />
        )}
        <fieldset className="flex flex-col gap-3 rounded-md border border-muted-foreground/70 p-3" data-testid="launch-mode">
          <legend className="px-1 text-sm font-medium">How to launch</legend>
          <div className="flex flex-wrap gap-x-6 gap-y-2">
            {(["now", "schedule", "recurring"] as const).map((m) => (
              <div key={m} className="flex items-center gap-2">
                <input
                  id={`launch-mode-${m}`}
                  type="radio"
                  name="launch-mode"
                  value={m}
                  checked={mode === m}
                  onChange={() => setMode(m)}
                  data-testid={`launch-mode-${m}`}
                  className="size-4 accent-primary"
                />
                <label htmlFor={`launch-mode-${m}`} className="text-sm">
                  {modeLabels[m]}
                </label>
              </div>
            ))}
          </div>
          {mode === "schedule" && (
            <div className="grid gap-4 sm:grid-cols-3" data-testid="launch-schedule">
              <ModeInput id="launch-schedule-date" label="Date" error={modeErrors.date}>
                {(props) => <Input {...props} type="date" value={date} onChange={(e) => setDate(e.target.value)} autoComplete="off" className={fieldBorder} />}
              </ModeInput>
              <ModeInput id="launch-schedule-time" label="Time" error={modeErrors.time}>
                {(props) => <Input {...props} type="time" step={1} value={time} onChange={(e) => setTime(e.target.value)} autoComplete="off" className={fieldBorder} />}
              </ModeInput>
              <ModeInput id="launch-schedule-zone" label="Time zone" hint="An IANA time zone, or UTC.">
                {(props) => <ZoneSelect {...props} value={zone} onChange={setZone} />}
              </ModeInput>
            </div>
          )}
          {mode === "recurring" && (
            <div className="grid gap-4 sm:grid-cols-2" data-testid="launch-recurring">
              <ModeInput id="launch-recurring-name" label="Name" error={modeErrors.name} hint="Unique among recurring jobs, in code, configuration and at runtime.">
                {(props) => (
                  <Input {...props} value={name} onChange={(e) => setName(e.target.value)} maxLength={200} autoComplete="off" spellCheck={false} className={cn("font-mono", fieldBorder)} />
                )}
              </ModeInput>
              <ModeInput id="launch-recurring-schedule" label="Schedule" error={modeErrors.schedule} hint="A cron expression, such as 0 9 * * 1, or @every and an interval, such as @every 00:15:00.">
                {(props) => (
                  <Input {...props} value={schedule} onChange={(e) => setSchedule(e.target.value)} maxLength={1000} autoComplete="off" spellCheck={false} className={cn("font-mono", fieldBorder)} />
                )}
              </ModeInput>
              <ModeInput id="launch-recurring-mode" label="Time mode">
                {(props) => (
                  <select {...props} value={timeMode} onChange={(e) => setTimeMode(e.target.value as TimeMode)} className={cn(selectClass, fieldBorder)}>
                    <option value="utc">UTC</option>
                    <option value="local">Local time in a time zone</option>
                  </select>
                )}
              </ModeInput>
              <ModeInput id="launch-recurring-zone" label="Time zone" hint={timeMode === "utc" ? "UTC mode runs in UTC." : "The schedule follows this zone's daylight-saving changes."}>
                {(props) => <ZoneSelect {...props} value={recurringZone} onChange={setRecurringZone} disabled={timeMode === "utc"} />}
              </ModeInput>
            </div>
          )}
          {mode === "recurring" && (
            <SchedulePreview schedule={schedule} timeMode={timeMode} timeZone={timeMode === "local" ? recurringZone : null} name={null} />
          )}
        </fieldset>
        <div>
          <ActionButton
            type="submit"
            busy={action.busy || blocked || !known}
            target={`a ${type.name} job`}
            aria-describedby={blocked && known ? "launch-operate-note" : undefined}
            data-testid="launch-submit"
          >
            Launch
          </ActionButton>
        </div>
      </form>
      <ActionMessageView message={action.message} ref={action.messageRef} />
    </div>
  );
}

interface ModeInputProps {
  id: string;
  label: string;
  error?: string;
  hint?: string;
  children: (props: { id: string; "aria-invalid"?: boolean; "aria-describedby"?: string }) => ReactNode;
}

function ModeInput({ id, label, error, hint, children }: ModeInputProps) {
  const described = [hint ? `${id}-hint` : null, error ? `${id}-error` : null].filter((x): x is string => x !== null);
  return (
    <div className="flex flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      {children({ id, "aria-invalid": error ? true : undefined, "aria-describedby": described.length > 0 ? described.join(" ") : undefined })}
      {hint && (
        <p id={`${id}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {error && (
        <p id={`${id}-error`} data-testid="field-error" className="text-sm text-destructive">
          {error}
        </p>
      )}
    </div>
  );
}
