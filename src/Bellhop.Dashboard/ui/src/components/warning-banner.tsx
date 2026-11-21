import type { ReactNode } from "react";
import { ShineBorder } from "@/components/magicui/shine-border";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";

// The one look of a warning that the dashboard's state needs attention, such as no worker running.
export function WarningBanner({ testId, title, children }: { testId: string; title: string; children: ReactNode }) {
  return (
    <Alert data-testid={testId} className="relative overflow-hidden border-warning/40 bg-warning-surface text-foreground">
      <ShineBorder borderWidth={2} duration={10} shineColor={["#f59e0b", "#ef4444"]} />
      <AlertTitle className="line-clamp-none text-warning">{title}</AlertTitle>
      <AlertDescription className="text-foreground">{children}</AlertDescription>
    </Alert>
  );
}
