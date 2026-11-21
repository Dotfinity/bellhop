import { useEffect, useRef } from "react";
import type { LastAction } from "@/lib/use-last-action";

interface LeftNoticeProps {
  // The last action, shown only once its row is gone.
  last: LastAction | null;
  listed: (target: string) => boolean;
  // Why the row went, such as "nightly-report is no longer stored."
  leftText: (target: string) => string;
}

// Both live regions are always present, so the result is announced when its row goes; focus, lost with the row,
// moves here.
export function LeftNotice({ last, listed, leftText }: LeftNoticeProps) {
  const ref = useRef<HTMLDivElement>(null);
  const shown = last !== null && !listed(last.target) ? last : null;

  useEffect(() => {
    const active = document.activeElement;
    if (shown !== null && (active === null || active === document.body)) {
      ref.current?.focus();
    }
  }, [shown]);

  const text = (failed: boolean) =>
    shown !== null && shown.message.failed === failed && (
      <>
        {shown.message.content} {leftText(shown.target)}
      </>
    );

  return (
    <div ref={ref} tabIndex={-1} className="rounded-sm text-sm focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring">
      <div role="status" data-testid="left-result">
        {text(false)}
      </div>
      <div role="alert" data-testid="left-error" className="text-destructive">
        {text(true)}
      </div>
    </div>
  );
}
