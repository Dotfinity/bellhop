import { useRef } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { ConfirmPrompt } from "@/components/confirm-prompt";
import { WarningBanner } from "@/components/warning-banner";
import type { StoreReset } from "@/lib/api";
import { formatUtc } from "@/lib/format";
import { acknowledgeStoreReset } from "@/lib/operate";
import { type ActionMessage, useAction } from "@/lib/use-action";

export const storeResetLostText =
  "Runtime-defined recurring jobs, the maintenance pause, queue pauses, runtime throttle limits and recurring-job pauses " +
  "may have been lost and are back at their defaults: a paused code-defined recurring job is active again. Nodes keep no " +
  "copy of them, so set again what is still needed. Every node using the store reports Degraded until the reset is acknowledged.";

export function storeResetTitle(reset: StoreReset): string {
  return `The store was reset at ${formatUtc(reset.resetAt)}, and nobody has acknowledged it.`;
}

interface StoreResetBannerProps {
  reset: StoreReset;
  operate: boolean;
  onDone: (message: ActionMessage) => void;
}

// Shown while the store records a reset nobody acknowledged. The acknowledgement names this reset, so one recorded
// after the page read it is refused rather than acknowledged unseen.
export function StoreResetBanner({ reset, operate, onDone }: StoreResetBannerProps) {
  const action = useAction(onDone);
  const acknowledge = useRef<HTMLButtonElement>(null);
  const target = `the store reset at ${formatUtc(reset.resetAt)}`;

  const cancel = () => {
    action.setConfirming(null);
    acknowledge.current?.focus();
  };

  // The controls sit outside the banner, whose alert role would announce every change within it.
  return (
    <div className="flex flex-col gap-2">
      <WarningBanner testId="store-reset-banner" title={storeResetTitle(reset)}>
        <p data-testid="store-reset-detail" data-reset-at={reset.resetAt}>
          {storeResetLostText}
        </p>
      </WarningBanner>
      {operate && (
        <div className="flex flex-col items-start gap-2">
          <ActionButton
            ref={acknowledge}
            variant="outline"
            size="sm"
            busy={action.busy}
            target={target}
            aria-expanded={action.confirming === "acknowledge"}
            onClick={() => action.setConfirming("acknowledge")}
          >
            Acknowledge
          </ActionButton>
          {action.confirming === "acknowledge" && (
            <ConfirmPrompt
              question={
                <>
                  Acknowledge the store reset at <strong>{formatUtc(reset.resetAt)}</strong>? Do so once what it may have
                  lost is set again: the nodes stop reporting Degraded for it.
                </>
              }
              target={`acknowledgement of ${target}`}
              busy={action.busy}
              onConfirm={() =>
                void action.run(
                  () => acknowledgeStoreReset(reset.resetAt),
                  () => "Acknowledged.",
                )
              }
              onCancel={cancel}
            />
          )}
          <ActionMessageView message={action.message} ref={action.messageRef} />
        </div>
      )}
    </div>
  );
}
