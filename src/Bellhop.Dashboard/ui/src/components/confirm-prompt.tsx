import { useEffect, useRef, type KeyboardEvent, type ReactNode } from "react";
import { ActionButton } from "@/components/action-button";

interface ConfirmPromptProps {
  question: ReactNode;
  // What is confirmed, for the buttons' accessible names, such as "pause of nightly-report".
  target: string;
  busy: boolean;
  onConfirm: () => void;
  onCancel: () => void;
}

// An inline confirmation: the dashboard has no dialog. It takes focus when it opens; Escape cancels.
export function ConfirmPrompt({ question, target, busy, onConfirm, onCancel }: ConfirmPromptProps) {
  const confirm = useRef<HTMLButtonElement>(null);
  useEffect(() => confirm.current?.focus(), []);

  const key = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === "Escape" && !busy) {
      event.preventDefault();
      onCancel();
    }
  };

  return (
    <div role="group" aria-label={`Confirm ${target}`} onKeyDown={key} data-testid="confirm" className="flex flex-col gap-3 rounded-md border border-muted-foreground/70 p-3">
      <p className="text-sm">{question}</p>
      <div className="flex flex-wrap gap-2">
        <ActionButton ref={confirm} size="sm" busy={busy} target={target} onClick={onConfirm}>
          Confirm
        </ActionButton>
        <ActionButton variant="outline" size="sm" busy={busy} target={target} onClick={onCancel}>
          Cancel
        </ActionButton>
      </div>
    </div>
  );
}
