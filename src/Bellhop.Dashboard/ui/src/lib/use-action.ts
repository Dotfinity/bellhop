import { useEffect, useRef, useState, type ReactNode, type RefObject } from "react";
import { actionErrorText } from "@/lib/operate";

export interface ActionMessage {
  failed: boolean;
  content: ReactNode;
}

export interface Action {
  busy: boolean;
  message: ActionMessage | null;
  // The action waiting for its inline confirmation, if any.
  confirming: string | null;
  setConfirming: (name: string | null) => void;
  messageRef: RefObject<HTMLDivElement | null>;
  run: <T>(act: () => Promise<T>, done: (result: T) => ReactNode, after?: (succeeded: boolean) => void) => Promise<void>;
}

// One target's actions (a recurring job, a queue, the bulk requeue): one runs at a time, and its result replaces
// the last. onDone re-reads the page, whatever the outcome, since a refused action may mean the target changed; it
// gets the result, which the page shows itself if the target leaves the page with that re-read.
export function useAction(onDone: (message: ActionMessage) => void): Action {
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<ActionMessage | null>(null);
  const [confirming, setConfirming] = useState<string | null>(null);
  const messageRef = useRef<HTMLDivElement | null>(null);
  const running = useRef(false);
  const ended = useRef(false);

  // The control that started an action may be gone once it ends (a confirmation, a closed form); focus then moves
  // to the result instead of falling back to the top of the page.
  useEffect(() => {
    if (!ended.current) {
      return;
    }

    ended.current = false;
    const active = document.activeElement;
    if (active === null || active === document.body) {
      messageRef.current?.focus();
    }
  });

  const run: Action["run"] = async (act, done, after) => {
    if (running.current) {
      return;
    }

    running.current = true;
    setBusy(true);
    setMessage(null);
    let next: ActionMessage;
    let succeeded = false;
    try {
      const result = await act();
      succeeded = true;
      next = { failed: false, content: done(result) };
    } catch (caught) {
      // A fault in describing a result must not say the action may not have been made: it was.
      next = succeeded ? { failed: false, content: "Done." } : { failed: true, content: actionErrorText(caught) };
    }

    // Set together, so the render that removes the confirmation is the one the focus check above sees.
    running.current = false;
    ended.current = true;
    setBusy(false);
    setMessage(next);
    setConfirming(null);
    after?.(succeeded);
    onDone(next);
  };

  return { busy, message, confirming, setConfirming, messageRef, run };
}
