import type { ComponentProps } from "react";
import { Badge } from "@/components/ui/badge";
import { stateLabel } from "@/lib/format";
import { cn } from "@/lib/utils";

const tones: Record<string, string> = {
  succeeded: "border-success/50 text-success",
  failed: "border-destructive/50 text-destructive",
  deadLettered: "border-destructive/50 text-destructive",
  unroutable: "border-warning/50 text-warning",
};

// A job's state, always as its name: the colour only repeats it.
export function StateBadge({ state, className, ...props }: { state: string } & ComponentProps<"span">) {
  return (
    <Badge variant="outline" className={cn(tones[state], className)} {...props}>
      {stateLabel(state)}
    </Badge>
  );
}
