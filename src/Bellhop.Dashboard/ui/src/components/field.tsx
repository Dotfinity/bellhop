import type { ReactNode } from "react";
import { cn } from "@/lib/utils";

// One term of a description list and what it holds; wide spans two columns from the small breakpoint up.
export function Field({ term, children, wide }: { term: string; children: ReactNode; wide?: boolean }) {
  return (
    <div className={cn("flex min-w-0 flex-col gap-1", wide && "sm:col-span-2")}>
      <dt className="text-sm text-muted-foreground">{term}</dt>
      <dd className="break-words">{children}</dd>
    </div>
  );
}
