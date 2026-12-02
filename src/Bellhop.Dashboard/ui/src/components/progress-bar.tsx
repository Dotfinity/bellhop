import { formatPercent } from "@/lib/format";
import { cn } from "@/lib/utils";

interface ProgressBarProps {
  fraction: number;
  testId: string;
  // The bar's accessible name: the id of an element that names it, or a name of its own.
  labelledBy?: string;
  label?: string;
  className?: string;
}

// A job's progress as a bar with its percentage, on the job page and in the jobs list.
export function ProgressBar({ fraction, testId, labelledBy, label, className }: ProgressBarProps) {
  return (
    <div className={cn("flex items-center gap-3", className)}>
      {/* A native bar: the dashboard's Content-Security-Policy allows no inline style to size a drawn one. */}
      <progress
        data-testid={testId}
        aria-labelledby={labelledBy}
        aria-label={label}
        max={1}
        value={fraction}
        className="h-2 w-full appearance-none overflow-hidden rounded-full bg-muted [&::-moz-progress-bar]:bg-primary [&::-webkit-progress-bar]:bg-muted [&::-webkit-progress-value]:bg-primary"
      />
      <span className="w-12 shrink-0 text-right font-medium tabular-nums">{formatPercent(fraction)}</span>
    </div>
  );
}
