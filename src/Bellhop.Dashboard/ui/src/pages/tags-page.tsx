import { useRef, useState, type ReactNode } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { ConfirmPrompt } from "@/components/confirm-prompt";
import { LeftNotice } from "@/components/left-notice";
import { OperateNote } from "@/components/operate-note";
import { TextLink } from "@/components/text-link";
import { Button } from "@/components/ui/button";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchTags, tagsUrl, type TagSummary } from "@/lib/api";
import { formatCount, plural } from "@/lib/format";
import { actOnTag, canOperate, maxTaggedPerRun, type TagAction, type TaggedJobsResult } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { jobsHash, tagsHash } from "@/lib/routes";
import { useAccess } from "@/lib/use-access";
import { type ActionMessage, useAction } from "@/lib/use-action";
import { useLastAction } from "@/lib/use-last-action";
import { useReread } from "@/lib/use-reread";

// The tags stored jobs carry, a page at a time in the store's order, each with its job counts and a link to its jobs,
// and the bulk requeue, cancel and delete of the jobs with a tag. The page is read on entry, after each action and on
// Refresh, not as the overview changes: a read counts the outcomes of every job of the page's tags.
export function TagsPage({ after }: { after: string | undefined }) {
  const [key, reread] = useReread("");
  const access = useAccess();
  const { data, error, loading } = useRefreshed(tagsUrl(after), fetchTags, key);
  const operate = canOperate(access);
  const [last, done] = useLastAction(reread);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Tags</h1>
      <p className="text-sm">
        Each tag a stored job carries, with how many jobs carry it, how many of those succeeded and how many failed: were
        dead-lettered. A job awaiting a retry, a cancelled job and a job in any other state count in neither. The counts are
        over the jobs still stored, so deleting jobs and retention lower them. Select a tag to list its jobs.
      </p>
      <div className="flex flex-wrap items-center gap-3 text-sm">
        <Button variant="outline" size="sm" onClick={reread} data-testid="tags-refresh">
          Refresh
        </Button>
        <span className="text-muted-foreground">
          The counts are read when the page opens, after an action and on Refresh; they do not follow the jobs live.
        </span>
      </div>
      {error && (
        <p role="status" data-testid="tags-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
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
            listed={(tag) => data.tags.some((summary) => summary.tag === tag)}
            leftText={(tag) => `Tag ${tag} is no longer listed here: no stored job carries it.`}
          />
          {data.tags.length === 0 ? (
            <p role="status" data-testid="tags-empty" className="text-sm text-muted-foreground">
              {after === undefined ? "No stored job carries a tag." : "No more tags follow."}
            </p>
          ) : (
            <Table data-testid="tags-table">
              <TableCaption className="sr-only">Tags, with how many stored jobs carry each and how they ended</TableCaption>
              <TableHeader>
                <TableRow>
                  <TableHead scope="col">Tag</TableHead>
                  <TableHead scope="col">Jobs</TableHead>
                  <TableHead scope="col">Succeeded</TableHead>
                  <TableHead scope="col">Failed (dead-lettered)</TableHead>
                  {operate && <TableHead scope="col">Actions on its jobs</TableHead>}
                </TableRow>
              </TableHeader>
              <TableBody>
                {data.tags.map((summary) => (
                  <TagRow key={summary.tag} summary={summary} operate={operate} onDone={done(summary.tag)} />
                ))}
              </TableBody>
            </Table>
          )}
          {(after !== undefined || data.next !== null) && (
            <div role="group" aria-label="Pages of tags" className="flex flex-wrap gap-4 text-sm">
              {after !== undefined && <TextLink href={tagsHash()}>First page</TextLink>}
              {data.next !== null && (
                <TextLink href={tagsHash(data.next)} data-testid="tags-next">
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

const tagActions: readonly TagAction[] = ["requeue", "cancel", "delete"];

const actionLabels: Record<TagAction, string> = {
  requeue: "Requeue jobs",
  cancel: "Cancel jobs",
  delete: "Delete jobs",
};

const restLabels: Record<TagAction, string> = {
  requeue: "Requeue the rest",
  cancel: "Cancel the rest",
  delete: "Delete the rest",
};

const doneVerbs: Record<TagAction, string> = {
  requeue: "Requeued",
  cancel: "Cancelled",
  delete: "Deleted",
};

// Why a job of the action was left unchanged, other than a held unique key.
const skipReasons: Record<TagAction, string> = {
  requeue: "that had not succeeded, been dead-lettered or been cancelled, or were gone",
  cancel: "that had finished or had already been asked to stop, or were gone",
  delete: "that were processing, or were gone",
};

function question(action: TagAction, tag: string): ReactNode {
  const name = <strong className="break-all">{tag}</strong>;
  switch (action) {
    case "requeue":
      return (
        <>
          Requeue every job tagged {name} that has succeeded, been dead-lettered or been cancelled? Each is enqueued again
          with its attempt number reset to zero; jobs in other states are left as they are.
        </>
      );
    case "cancel":
      return (
        <>
          Cancel every job tagged {name} that has not finished? A processing job is asked to stop; finished jobs are left as
          they are.
        </>
      );
    default:
      return (
        <>
          Delete every job tagged {name} that is not processing, with its history, logs and parameters? This cannot be
          undone; processing jobs are left as they are.
        </>
      );
  }
}

// The continuation of a delete that stopped at the server's bound asks again: it deletes jobs the first answer did not.
function restQuestion(tag: string): ReactNode {
  return (
    <>
      Delete the rest of the jobs tagged <strong className="break-all">{tag}</strong> that are not processing, with their
      history, logs and parameters? This cannot be undone; processing jobs are left as they are.
    </>
  );
}

// The action name a delete continuation waits for its confirmation under, which no button of the row has.
const confirmingRest = "delete-rest";

function resultText(action: TagAction, result: TaggedJobsResult): ReactNode {
  const { changed, skipped, skippedKeyHeld: held } = result;
  const sentences: string[] = [];
  if (changed === 0 && skipped === 0 && !result.more) {
    sentences.push("No stored job carries this tag.");
  } else {
    sentences.push(`${doneVerbs[action]} ${changed} ${plural(changed, "job", "jobs")}.`);
    const otherwise = skipped - held;
    if (otherwise > 0) {
      sentences.push(`Skipped ${otherwise} ${plural(otherwise, "job", "jobs")} ${skipReasons[action]}.`);
    }

    if (held > 0) {
      sentences.push(`Skipped ${held} because ${plural(held, "another active job holds its unique key", "other active jobs hold their unique keys")}.`);
    }

    if (skipped === 0) {
      sentences.push("None was skipped.");
    }
  }

  if (result.more) {
    sentences.push(`A run takes at most ${formatCount(maxTaggedPerRun)} jobs and more may carry the tag: ${restLabels[action].toLowerCase()} to go on.`);
  }

  return (
    <span data-changed={changed} data-skipped={skipped} data-skipped-key-held={held} data-more={result.more}>
      {sentences.join(" ")}
    </span>
  );
}

interface Rest {
  action: TagAction;
  after: string;
}

function TagRow({ summary, operate, onDone }: { summary: TagSummary; operate: boolean; onDone: (message: ActionMessage) => void }) {
  const action = useAction(onDone);
  // Where the last run stopped, while it stopped at the server's bound, so the rest can be done without asking again.
  const [rest, setRest] = useState<Rest | null>(null);
  const buttons = useRef<Partial<Record<TagAction, HTMLButtonElement | null>>>({});
  const restButton = useRef<HTMLButtonElement | null>(null);
  const confirming = tagActions.find((a) => a === action.confirming) ?? null;
  const target = `the jobs tagged ${summary.tag}`;

  const run = (kind: TagAction, after: string | null) =>
    void action.run(
      () => actOnTag(kind, summary.tag, after),
      (result) => {
        setRest(result.next === null ? null : { action: kind, after: result.next });
        return resultText(kind, result);
      },
    );

  const cancel = () => {
    action.setConfirming(null);
    if (confirming !== null) {
      buttons.current[confirming]?.focus();
    }
  };

  const cancelRest = () => {
    action.setConfirming(null);
    restButton.current?.focus();
  };

  return (
    <TableRow data-tag={summary.tag}>
      <TableHead scope="row" className="min-w-40 font-medium break-all whitespace-normal">
        <TextLink href={jobsHash({ tag: summary.tag })} data-testid="tag-jobs-link">
          {summary.tag}
        </TextLink>
      </TableHead>
      <TableCell className="tabular-nums" data-jobs={summary.jobs}>
        {formatCount(summary.jobs)}
      </TableCell>
      <TableCell className="tabular-nums" data-succeeded={summary.succeeded}>
        {formatCount(summary.succeeded)}
      </TableCell>
      <TableCell className="tabular-nums" data-failed={summary.failed}>
        {formatCount(summary.failed)}
      </TableCell>
      {operate && (
        <TableCell className="min-w-72 whitespace-normal">
          <div className="flex flex-col gap-2">
            <div role="group" aria-label={`Actions on ${target}`} className="flex flex-wrap gap-2">
              {tagActions.map((kind) => (
                <ActionButton
                  key={kind}
                  ref={(button) => {
                    buttons.current[kind] = button;
                  }}
                  variant="outline"
                  size="sm"
                  busy={action.busy}
                  target={target}
                  aria-expanded={confirming === kind}
                  data-tag-action={kind}
                  onClick={() => {
                    setRest(null);
                    action.setConfirming(kind);
                  }}
                >
                  {actionLabels[kind]}
                </ActionButton>
              ))}
            </div>
            {confirming !== null && (
              <ConfirmPrompt
                key={confirming}
                question={question(confirming, summary.tag)}
                target={`${confirming} of ${target}`}
                busy={action.busy}
                onConfirm={() => run(confirming, null)}
                onCancel={cancel}
              />
            )}
            <ActionMessageView message={action.message} ref={action.messageRef} />
            {rest !== null && (action.confirming === null || action.confirming === confirmingRest) && (
              <div>
                <ActionButton
                  ref={restButton}
                  variant="outline"
                  size="sm"
                  busy={action.busy}
                  target={target}
                  aria-expanded={rest.action === "delete" ? action.confirming === confirmingRest : undefined}
                  data-testid="tag-rest"
                  onClick={() => (rest.action === "delete" ? action.setConfirming(confirmingRest) : run(rest.action, rest.after))}
                >
                  {restLabels[rest.action]}
                </ActionButton>
              </div>
            )}
            {rest !== null && action.confirming === confirmingRest && (
              <ConfirmPrompt
                question={restQuestion(summary.tag)}
                target={`delete of the rest of ${target}`}
                busy={action.busy}
                onConfirm={() => run(rest.action, rest.after)}
                onCancel={cancelRest}
              />
            )}
          </div>
        </TableCell>
      )}
    </TableRow>
  );
}
