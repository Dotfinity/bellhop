import { useRef } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { ConfirmPrompt } from "@/components/confirm-prompt";
import { LeftNotice } from "@/components/left-notice";
import { OperateNote } from "@/components/operate-note";
import { Badge } from "@/components/ui/badge";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchQueues, queuesUrl, type QueueStatus } from "@/lib/api";
import { formatCount, plural } from "@/lib/format";
import { canOperate, pauseQueue, resumeQueue } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { useAccess } from "@/lib/use-access";
import { type ActionMessage, useAction } from "@/lib/use-action";
import { useLastAction } from "@/lib/use-last-action";
import { useReread } from "@/lib/use-reread";

// Every queue that holds an enqueued job or has a setting (paused, or a concurrency limit), with its depth and the
// pause and resume actions. A paused queue with no jobs is listed too, so it can be resumed.
export function QueuesPage({ refresh }: { refresh: string }) {
  const [key, reread] = useReread(refresh);
  const access = useAccess();
  const { data, error, loading } = useRefreshed(queuesUrl, fetchQueues, key);
  const operate = canOperate(access);
  const total = data === null ? 0 : data.queues.reduce((sum, queue) => sum + queue.depth, 0);
  const [last, done] = useLastAction(reread);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Queues</h1>
      {error && (
        <p role="status" data-testid="queues-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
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
          <p
            data-testid="maintenance"
            data-maintenance={data.maintenanceOn ? "on" : "off"}
            className={
              data.maintenanceOn
                ? "rounded-md border border-warning/40 bg-warning-surface px-4 py-3 text-sm"
                : "rounded-md border px-4 py-3 text-sm"
            }
          >
            {data.maintenanceOn
              ? "The maintenance pause is on: no node claims a job from any queue until it is turned off. The dashboard does not turn it on or off."
              : "The maintenance pause is off."}
          </p>
          <p data-state="enqueued" className="text-sm">
            <span className="font-semibold tabular-nums" data-count={total}>
              {formatCount(total)}
            </span>{" "}
            {plural(total, "enqueued job in all queues.", "enqueued jobs in all queues.")}
          </p>
          <OperateNote access={access} />
          <LeftNotice
            last={last}
            listed={(name) => data.queues.some((queue) => queue.name === name)}
            leftText={(name) => `Queue ${name} is no longer listed: it holds no enqueued job and has no setting.`}
          />
          {data.queues.length === 0 ? (
            <p role="status" data-testid="queues-empty" className="text-sm text-muted-foreground">
              No queue holds an enqueued job or has a setting.
            </p>
          ) : (
            <Table data-testid="queues-table">
              <TableCaption className="sr-only">Queues, with the enqueued jobs each holds</TableCaption>
              <TableHeader>
                <TableRow>
                  <TableHead scope="col">Queue</TableHead>
                  <TableHead scope="col">Depth (enqueued jobs)</TableHead>
                  <TableHead scope="col">State</TableHead>
                  <TableHead scope="col">Concurrency limit</TableHead>
                  {operate && <TableHead scope="col">Actions</TableHead>}
                </TableRow>
              </TableHeader>
              <TableBody>
                {data.queues.map((queue) => (
                  <QueueRow key={queue.name} queue={queue} operate={operate} onDone={done(queue.name)} />
                ))}
              </TableBody>
            </Table>
          )}
        </>
      )}
    </>
  );
}

function QueueRow({ queue, operate, onDone }: { queue: QueueStatus; operate: boolean; onDone: (message: ActionMessage) => void }) {
  const action = useAction(onDone);
  const toggle = useRef<HTMLButtonElement>(null);

  const cancel = () => {
    action.setConfirming(null);
    toggle.current?.focus();
  };

  return (
    <TableRow data-queue={queue.name} data-queue-state={queue.paused ? "paused" : "active"}>
      <TableHead scope="row" className="font-medium break-all whitespace-normal">
        {queue.name}
      </TableHead>
      <TableCell className="tabular-nums" data-depth={queue.depth}>
        {formatCount(queue.depth)}
      </TableCell>
      <TableCell>
        <Badge variant="outline" className={queue.paused ? "border-warning/50 text-warning" : "border-success/50 text-success"}>
          {queue.paused ? "Paused" : "Active"}
        </Badge>
      </TableCell>
      <TableCell className="tabular-nums" data-limit={queue.concurrencyLimit ?? ""}>
        {queue.concurrencyLimit === null ? "None" : formatCount(queue.concurrencyLimit)}
      </TableCell>
      {operate && (
        <TableCell className="min-w-64 whitespace-normal">
          <div className="flex flex-col gap-2">
            <div>
              <ActionButton
                ref={toggle}
                variant="outline"
                size="sm"
                busy={action.busy}
                target={queue.name}
                aria-expanded={queue.paused ? undefined : action.confirming === "pause"}
                onClick={() =>
                  queue.paused
                    ? void action.run(
                        () => resumeQueue(queue.name),
                        (r) => (r.changed ? "Resumed." : "Already active."),
                      )
                    : action.setConfirming("pause")
                }
              >
                {queue.paused ? "Resume" : "Pause"}
              </ActionButton>
            </div>
            {action.confirming === "pause" && !queue.paused && (
              <ConfirmPrompt
                question={
                  <>
                    Pause queue <strong className="break-all">{queue.name}</strong>? No job is claimed from it until it is
                    resumed.
                  </>
                }
                target={`pause of queue ${queue.name}`}
                busy={action.busy}
                onConfirm={() =>
                  void action.run(
                    () => pauseQueue(queue.name),
                    (r) => (r.changed ? "Paused." : "Already paused."),
                  )
                }
                onCancel={cancel}
              />
            )}
            <ActionMessageView message={action.message} ref={action.messageRef} />
          </div>
        </TableCell>
      )}
    </TableRow>
  );
}
