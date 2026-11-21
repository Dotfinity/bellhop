import { ShineBorder } from "@/components/magicui/shine-border";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";
import type { WorkerStatus } from "@/lib/api";
import { formatUtc } from "@/lib/format";

export const noWorkerTitle = "No worker is running, so enqueued and scheduled jobs will not run.";

export function noWorkerDetail(worker: WorkerStatus): string {
  return worker.lastSeenAt === null
    ? "No worker has connected to this store."
    : `The last worker was seen at ${formatUtc(worker.lastSeenAt)}.`;
}

// REQ-341: on every page while no node with the worker registered sent a heartbeat within NodeLostAfter.
export function NoWorkerBanner({ worker }: { worker: WorkerStatus }) {
  if (worker.running) {
    return null;
  }

  return (
    <Alert data-testid="no-worker-banner" className="relative overflow-hidden border-warning/40 bg-warning-surface text-foreground">
      <ShineBorder borderWidth={2} duration={10} shineColor={["#f59e0b", "#ef4444"]} />
      <AlertTitle className="line-clamp-none text-warning">{noWorkerTitle}</AlertTitle>
      <AlertDescription className="text-foreground">
        <p data-testid="no-worker-detail">{noWorkerDetail(worker)}</p>
      </AlertDescription>
    </Alert>
  );
}
