import type { RefObject } from "react";
import type { ActionMessage } from "@/lib/use-action";

// Both live regions are always present, so a result is announced when it appears; it is text and links, never markup.
export function ActionMessageView({ message, ref }: { message: ActionMessage | null; ref: RefObject<HTMLDivElement | null> }) {
  return (
    <div ref={ref} tabIndex={-1} className="rounded-sm text-sm focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring">
      <div role="status" data-testid="action-result">
        {message !== null && !message.failed && message.content}
      </div>
      <div role="alert" data-testid="action-error" className="text-destructive">
        {message !== null && message.failed && message.content}
      </div>
    </div>
  );
}
