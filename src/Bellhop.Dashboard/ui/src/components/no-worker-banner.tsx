import { WarningBanner } from "@/components/warning-banner";
import type { WorkerStatus } from "@/lib/api";
import { formatUtc } from "@/lib/format";

export const noWorkerTitle = "No worker is running, so enqueued and scheduled jobs will not run.";

export function noWorkerDetail(worker: WorkerStatus): string {
  return worker.lastSeenAt === null
    ? "No worker has connected to this store."
    : `The last worker was seen at ${formatUtc(worker.lastSeenAt)}.`;
}

// Shown on every page while no node with the worker registered sent a heartbeat within NodeLostAfter.
export function NoWorkerBanner({ worker }: { worker: WorkerStatus }) {
  if (worker.running) {
    return null;
  }

  return (
    <WarningBanner testId="no-worker-banner" title={noWorkerTitle}>
      <p data-testid="no-worker-detail">{noWorkerDetail(worker)}</p>
    </WarningBanner>
  );
}
