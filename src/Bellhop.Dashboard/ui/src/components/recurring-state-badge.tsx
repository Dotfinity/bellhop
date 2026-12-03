import type { ComponentProps } from "react";
import { Badge } from "@/components/ui/badge";
import type { RecurringState } from "@/lib/api";
import { recurringStateLabel } from "@/lib/format";
import { cn } from "@/lib/utils";

const tones: Record<string, string> = {
  active: "border-success/50 text-success",
  paused: "border-warning/50 text-warning",
  orphaned: "border-destructive/50 text-destructive",
};

// A recurring job's state, always as its name: the colour only repeats it.
export function RecurringStateBadge({ state, className, ...props }: { state: RecurringState } & ComponentProps<"span">) {
  return (
    <Badge variant="outline" className={cn(tones[state], className)} {...props}>
      {recurringStateLabel(state)}
    </Badge>
  );
}
