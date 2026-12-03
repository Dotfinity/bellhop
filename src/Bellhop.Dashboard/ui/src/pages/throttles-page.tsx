import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { JobLink } from "@/components/job-link";
import { LeftNotice } from "@/components/left-notice";
import { OperateNote } from "@/components/operate-note";
import { TextLink } from "@/components/text-link";
import { Input } from "@/components/ui/input";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchThrottles, throttlesUrl, type RateLimit, type RateLimitKind, type ThrottleKey } from "@/lib/api";
import { fieldBorder, selectClass } from "@/lib/field-styles";
import { formatCount, formatDuration, formatUtc, plural } from "@/lib/format";
import { canOperate, setConcurrencyKeyMax, setRateLimit } from "@/lib/operate";
import { useRefreshed, useThrottledKey } from "@/lib/refreshed";
import { throttlesHash } from "@/lib/routes";
import { useAccess } from "@/lib/use-access";
import { type Action, type ActionMessage, useAction } from "@/lib/use-action";
import { useLastAction } from "@/lib/use-last-action";
import { useReread } from "@/lib/use-reread";
import { cn } from "@/lib/utils";

const columns = 7;

// How often at most the page reads the keys again as the overview changes: a read counts every key's holders and
// waiting jobs. An action's result is read back at once.
const rereadIntervalMs = 15000;

// The throttle keys, a page at a time in key order: each key's limits, the jobs holding it and the jobs waiting for
// it, and for operators the change of a key's Max or rate limit, a listed key's or any other.
export function ThrottlesPage({ after, refresh }: { after: string | undefined; refresh: string }) {
  const [key, reread] = useReread(useThrottledKey(refresh, rereadIntervalMs));
  const access = useAccess();
  const { data, error, loading } = useRefreshed(throttlesUrl(after), fetchThrottles, key);
  const operate = canOperate(access);
  const [last, done] = useLastAction(reread);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Throttles</h1>
      <p className="text-sm">
        Each key with a concurrency Max or a rate limit, and each concurrency key a processing job holds. A concurrency key
        without a Max is a mutex: one of its jobs runs at a time. Running counts the processing jobs of every namespace
        sharing the store, which the Max is judged against; holders and waiting jobs are this namespace's. A limit changed
        here is stored, so it holds on every node, also after restarts, until it is changed again or the application sets
        it in code when it starts. Jobs already running are never stopped by a lower limit. The list follows the jobs at
        most every {rereadIntervalMs / 1000} seconds.
      </p>
      {error && (
        <p role="status" data-testid="throttles-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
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
          <OperateNote access={access} />
          <LeftNotice
            last={last}
            listed={(name) => data.keys.some((throttle) => throttle.key === name)}
            leftText={(name) => `Key ${name} is no longer listed here: it has no limit set and no job holds it.`}
          />
          {data.keys.length === 0 ? (
            <p role="status" data-testid="throttles-empty" className="text-sm text-muted-foreground">
              {after === undefined ? "No key has a limit set or a job holding it." : "No more keys follow."}
            </p>
          ) : (
            <Table data-testid="throttles-table">
              <TableCaption className="sr-only">Throttle keys, with their limits, holders and waiting jobs</TableCaption>
              <TableHeader>
                <TableRow>
                  <TableHead scope="col">Key</TableHead>
                  <TableHead scope="col">Concurrency Max</TableHead>
                  <TableHead scope="col">Rate limit</TableHead>
                  <TableHead scope="col">Running</TableHead>
                  <TableHead scope="col">Holders here</TableHead>
                  <TableHead scope="col">Waiting</TableHead>
                  <TableHead scope="col">Longest wait</TableHead>
                  {operate && <TableHead scope="col">Actions</TableHead>}
                </TableRow>
              </TableHeader>
              <TableBody>
                {data.keys.map((throttle) => (
                  <ThrottleRow key={throttle.key} throttle={throttle} operate={operate} onDone={done(throttle.key)} />
                ))}
              </TableBody>
            </Table>
          )}
          {(after !== undefined || data.next !== null) && (
            <div role="group" aria-label="Pages of throttle keys" className="flex flex-wrap gap-4 text-sm">
              {after !== undefined && <TextLink href={throttlesHash()}>First page</TextLink>}
              {data.next !== null && (
                <TextLink href={throttlesHash(data.next)} data-testid="throttles-next">
                  Next page
                </TextLink>
              )}
            </div>
          )}
          {operate && <OtherKey onDone={reread} />}
        </>
      )}
    </>
  );
}

function rateLimitText(limit: RateLimit): string {
  return `${formatCount(limit.limit)} ${plural(limit.limit, "start", "starts")} per ${formatDuration(limit.window)}, ${limit.kind === "sliding" ? "sliding" : "fixed"} windows`;
}

function ThrottleRow({ throttle, operate, onDone }: { throttle: ThrottleKey; operate: boolean; onDone: (message: ActionMessage) => void }) {
  const action = useAction(onDone);
  const [editing, setEditing] = useState(false);
  const toggle = useRef<HTMLButtonElement>(null);
  const id = useId();

  const close = () => {
    setEditing(false);
    toggle.current?.focus();
  };

  return (
    <>
      <TableRow data-throttle-key={throttle.key}>
        <TableHead scope="row" className="min-w-32 font-medium break-all whitespace-normal">
          {throttle.key}
        </TableHead>
        <TableCell className="tabular-nums" data-max={throttle.max ?? ""}>
          {throttle.max === null ? "None: one at a time" : formatCount(throttle.max)}
        </TableCell>
        <TableCell className="min-w-44 whitespace-normal" data-rate-limit={throttle.rateLimit === null ? "" : `${throttle.rateLimit.limit}/${throttle.rateLimit.window}/${throttle.rateLimit.kind}`}>
          {throttle.rateLimit === null ? "None" : rateLimitText(throttle.rateLimit)}
        </TableCell>
        <TableCell className="tabular-nums" data-running={throttle.running}>
          {formatCount(throttle.running)}
        </TableCell>
        <TableCell className="whitespace-normal" data-testid="holders" data-holders={throttle.holders.length}>
          {throttle.holders.length === 0 ? (
            "None"
          ) : (
            <ul className="flex flex-col gap-0.5">
              {throttle.holders.map((holder) => (
                <li key={holder}>
                  <JobLink id={holder} className="font-mono" />
                </li>
              ))}
            </ul>
          )}
        </TableCell>
        <TableCell className="tabular-nums" data-waiting={throttle.waiting}>
          {formatCount(throttle.waiting)}
        </TableCell>
        <TableCell className="tabular-nums" data-waiting-since={throttle.waitingSince ?? ""}>
          {throttle.waitingSince === null ? (
            "None waiting"
          ) : (
            <>
              Since <time dateTime={throttle.waitingSince}>{formatUtc(throttle.waitingSince)}</time>
            </>
          )}
        </TableCell>
        {operate && (
          <TableCell>
            <ActionButton
              ref={toggle}
              variant="outline"
              size="sm"
              busy={action.busy}
              target={`of key ${throttle.key}`}
              aria-expanded={editing}
              aria-controls={editing ? `${id}-limits` : undefined}
              onClick={() => (editing ? close() : setEditing(true))}
            >
              Change limits
            </ActionButton>
          </TableCell>
        )}
      </TableRow>
      {operate && (editing || action.message !== null) && (
        <TableRow data-limits-of={throttle.key}>
          <TableCell colSpan={columns + 1} className="whitespace-normal">
            <div className="flex flex-col gap-3">
              {editing && <LimitForms id={`${id}-limits`} fixedKey={throttle.key} current={throttle} action={action} />}
              <ActionMessageView message={action.message} ref={action.messageRef} />
            </div>
          </TableCell>
        </TableRow>
      )}
    </>
  );
}

// For a key the page does not list: a concurrency key with no Max yet and no job holding it, or a key on another page.
function OtherKey({ onDone }: { onDone: () => void }) {
  const action = useAction(onDone);
  return (
    <section aria-labelledby="other-key-heading" data-testid="other-key" className="flex flex-col gap-4 rounded-xl border p-4">
      <h2 id="other-key-heading" className="text-lg font-medium">
        Set a limit for a key
      </h2>
      <LimitForms id="other-key" fixedKey={null} current={null} action={action} />
      <ActionMessageView message={action.message} ref={action.messageRef} />
    </section>
  );
}

// A number is sent as a JSON number and anything else as it was typed, so the server says why it is refused.
function numberOrText(text: string): number | string {
  const trimmed = text.trim();
  return /^-?\d+(\.\d+)?$/.test(trimmed) ? Number(trimmed) : trimmed;
}

interface LimitFormsProps {
  id: string;
  // The key of a listed row; null to take the key from a field.
  fixedKey: string | null;
  current: ThrottleKey | null;
  action: Action;
}

function LimitForms({ id, fixedKey, current, action }: LimitFormsProps) {
  const [keyText, setKeyText] = useState("");
  const [max, setMax] = useState(current?.max?.toString() ?? "");
  const [limit, setLimit] = useState(current?.rateLimit?.limit.toString() ?? "");
  const [windowText, setWindowText] = useState(current?.rateLimit?.window ?? "");
  const [kind, setKind] = useState<RateLimitKind>(current?.rateLimit?.kind ?? "fixed");
  const first = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (fixedKey !== null) {
      first.current?.focus();
    }
  }, [fixedKey]);

  const keyName = fixedKey ?? keyText.trim();
  const of = fixedKey === null ? "the key" : `key ${fixedKey}`;

  const saveMax = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const value = numberOrText(max);
    void action.run(
      () => setConcurrencyKeyMax(keyName, value),
      (r) => (r.changed ? `Set the Max of ${keyName} to ${max.trim()}.` : `Unchanged: ${keyName} already has this Max.`),
    );
  };

  const removeMax = () =>
    void action.run(
      () => setConcurrencyKeyMax(keyName, null),
      (r) => (r.changed ? `Removed the Max of ${keyName}: it is a mutex again, one job at a time.` : `Unchanged: ${keyName} has no Max.`),
    );

  const saveRate = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const value = { limit: numberOrText(limit), window: windowText.trim(), kind };
    void action.run(
      () => setRateLimit(keyName, value),
      (r) => (r.changed ? `Set the rate limit of ${keyName}.` : `Unchanged: ${keyName} already has this rate limit.`),
    );
  };

  const removeRate = () =>
    void action.run(
      () => setRateLimit(keyName, null),
      (r) => (r.changed ? `Removed the rate limit of ${keyName}: its jobs start without limit.` : `Unchanged: ${keyName} has no rate limit.`),
    );

  return (
    <div id={id} data-testid="limit-forms" className="grid gap-4 lg:grid-cols-2">
      {fixedKey === null && (
        <div className="flex max-w-md flex-col gap-1.5 lg:col-span-2">
          <label htmlFor={`${id}-key`} className="text-sm font-medium">
            Key
          </label>
          <Input
            id={`${id}-key`}
            name="key"
            value={keyText}
            onChange={(e) => setKeyText(e.target.value)}
            autoComplete="off"
            spellCheck={false}
            className={cn("font-mono", fieldBorder)}
          />
        </div>
      )}
      <form onSubmit={saveMax} aria-label={`Concurrency Max of ${of}`} className="flex flex-col gap-3 rounded-md border border-muted-foreground/70 p-3">
        <div className="flex max-w-md flex-col gap-1.5">
          <label htmlFor={`${id}-max`} className="text-sm font-medium">
            Concurrency Max
          </label>
          <Input
            ref={first}
            id={`${id}-max`}
            name="max"
            inputMode="numeric"
            value={max}
            onChange={(e) => setMax(e.target.value)}
            aria-describedby={`${id}-max-hint`}
            autoComplete="off"
            className={fieldBorder}
          />
          <p id={`${id}-max-hint`} className="text-sm text-muted-foreground">
            The most jobs with this concurrency key processing at once across all nodes, at least 1. Without a Max the key is
            a mutex.
          </p>
        </div>
        <div className="flex flex-wrap gap-2">
          <ActionButton type="submit" size="sm" busy={action.busy} target={`of ${of}`}>
            Save Max
          </ActionButton>
          <ActionButton variant="outline" size="sm" busy={action.busy} target={`of ${of}`} onClick={removeMax}>
            Remove Max
          </ActionButton>
        </div>
      </form>
      <form onSubmit={saveRate} aria-label={`Rate limit of ${of}`} className="flex flex-col gap-3 rounded-md border border-muted-foreground/70 p-3">
        <div className="grid gap-4 sm:grid-cols-3 lg:grid-cols-2 xl:grid-cols-3">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={`${id}-limit`} className="text-sm font-medium">
              Starts per window
            </label>
            <Input
              id={`${id}-limit`}
              name="limit"
              inputMode="numeric"
              value={limit}
              onChange={(e) => setLimit(e.target.value)}
              autoComplete="off"
              className={fieldBorder}
            />
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={`${id}-window`} className="text-sm font-medium">
              Window
            </label>
            <Input
              id={`${id}-window`}
              name="window"
              value={windowText}
              onChange={(e) => setWindowText(e.target.value)}
              aria-describedby={`${id}-window-hint`}
              autoComplete="off"
              spellCheck={false}
              className={cn("font-mono", fieldBorder)}
            />
            <p id={`${id}-window-hint`} className="text-sm text-muted-foreground">
              As [d.]hh:mm:ss, such as 00:01:00 for a minute; up to 30 days.
            </p>
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={`${id}-kind`} className="text-sm font-medium">
              Windows
            </label>
            <select
              id={`${id}-kind`}
              name="kind"
              value={kind}
              onChange={(e) => setKind(e.target.value as RateLimitKind)}
              className={cn(selectClass, fieldBorder)}
            >
              <option value="fixed">Fixed, back to back</option>
              <option value="sliding">Sliding, up to each start</option>
            </select>
          </div>
        </div>
        <div className="flex flex-wrap gap-2">
          <ActionButton type="submit" size="sm" busy={action.busy} target={`of ${of}`}>
            Save rate limit
          </ActionButton>
          <ActionButton variant="outline" size="sm" busy={action.busy} target={`of ${of}`} onClick={removeRate}>
            Remove rate limit
          </ActionButton>
        </div>
      </form>
    </div>
  );
}
