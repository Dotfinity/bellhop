import type { ComponentProps, MouseEvent, ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";

type ActionButtonProps = Omit<ComponentProps<typeof Button>, "children" | "disabled"> & {
  children: ReactNode;
  // Read after the visible text by assistive technology, so each row's buttons have their own names.
  target: string;
  busy: boolean;
};

// While an action runs its buttons are marked disabled but keep focus: a disabled button would drop it to the page.
export function ActionButton({ children, target, busy, onClick, className, type = "button", ...props }: ActionButtonProps) {
  const click = (event: MouseEvent<HTMLButtonElement>) => {
    if (busy) {
      event.preventDefault();
      return;
    }

    onClick?.(event);
  };

  return (
    <Button
      type={busy && type === "submit" ? "button" : type}
      aria-disabled={busy || undefined}
      onClick={click}
      className={cn("aria-disabled:cursor-not-allowed aria-disabled:opacity-50", className)}
      {...props}
    >
      {children}
      <span className="sr-only"> {target}</span>
    </Button>
  );
}
