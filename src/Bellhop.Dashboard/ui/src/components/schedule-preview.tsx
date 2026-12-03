import { useId } from "react";
import type { TimeMode } from "@/lib/api";
import { formatZoned } from "@/lib/format";
import { useSchedulePreview } from "@/lib/use-schedule-preview";
import { cn } from "@/lib/utils";

interface SchedulePreviewProps {
  schedule: string;
  timeMode: TimeMode;
  // The IANA id in local mode; null in UTC mode, or while none is chosen.
  timeZone: string | null;
  // The stored job whose schedule is edited, so its validity window trims the runs; null for a job not stored yet.
  name: string | null;
}

// The next runs of the schedule in a form, up to five, as the server computes them from the store's clock: what saving
// it would store. A schedule the server refuses shows its explanation instead. It only informs: saving is never held
// back by it, and the server checks what is saved again.
export function SchedulePreview({ schedule, timeMode, timeZone, name }: SchedulePreviewProps) {
  const id = useId();
  const { preview, problem, refused, pending } = useSchedulePreview(schedule, timeMode, timeZone, name);
  if (schedule.trim() === "") {
    return null;
  }

  // The server's refusal; an unanswered read is not the schedule's fault, so it is told apart.
  const failed = problem !== null && !refused;
  const runs = problem === null ? preview : null;
  return (
    <div
      data-testid="schedule-preview-panel"
      data-pending={pending}
      aria-busy={pending}
      className="flex flex-col gap-1.5 rounded-md border border-dashed border-muted-foreground/70 px-3 py-2 text-sm"
    >
      {problem === null && preview === null && <p className="text-muted-foreground">Previewing the next runs…</p>}
      {/* Polite and updated only once typing pauses, so the runs or the refusal are announced once per pause, not on
          every key; runs kept from the last read keep their nodes, so only what changed is read out. */}
      <div role="status" aria-live="polite" className="flex flex-col gap-1.5">
        {problem !== null && (
          <p data-testid={failed ? "schedule-preview-error" : "schedule-preview-problem"} className={cn(!failed && "text-destructive")}>
            {problem}
          </p>
        )}
        {runs !== null && (
          <>
            <p id={`${id}-heading`} className="font-medium">
              Next runs, in <span data-testid="schedule-preview-zone">{runs.timeZone}</span>:
            </p>
            {runs.occurrences.length === 0 ? (
              <p data-testid="schedule-preview-none">The schedule has no further run.</p>
            ) : (
              <ol data-testid="schedule-preview" aria-labelledby={`${id}-heading`} className="flex flex-col gap-0.5 tabular-nums">
                {runs.occurrences.map((run) => (
                  <li key={run}>
                    <time dateTime={run}>{formatZoned(run, runs.timeZone)}</time>
                  </li>
                ))}
              </ol>
            )}
          </>
        )}
      </div>
    </div>
  );
}
