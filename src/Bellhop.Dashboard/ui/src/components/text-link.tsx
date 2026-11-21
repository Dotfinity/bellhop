import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

// Links in text are underlined, so they do not rely on colour to stand out.
export function TextLink({ className, ...props }: ComponentProps<"a">) {
  return (
    <a
      className={cn(
        "rounded-sm underline underline-offset-4 hover:no-underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring",
        className,
      )}
      {...props}
    />
  );
}
