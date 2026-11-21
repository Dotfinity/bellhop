import { useCallback, useState } from "react";
import type { ActionMessage } from "@/lib/use-action";

export interface LastAction {
  target: string;
  message: ActionMessage;
}

// The last action made on one of a page's rows, so the page can still show its result when the re-read after it
// removes the row: a removed recurring job, a resumed queue that holds no job.
export function useLastAction(reread: () => void): [LastAction | null, (target: string) => (message: ActionMessage) => void] {
  const [last, setLast] = useState<LastAction | null>(null);
  const done = useCallback(
    (target: string) => (message: ActionMessage) => {
      setLast({ target, message });
      reread();
    },
    [reread],
  );
  return [last, done];
}
