import { TextLink } from "@/components/text-link";

interface PagerProps {
  // What is paged, as the group's accessible name, such as "Pages of queues".
  label: string;
  // Given past the first page.
  firstHref?: string;
  // Given when a page follows.
  nextHref?: string;
  nextTestId: string;
}

export function Pager({ label, firstHref, nextHref, nextTestId }: PagerProps) {
  return firstHref === undefined && nextHref === undefined ? null : (
    <div role="group" aria-label={label} className="flex flex-wrap gap-4 text-sm">
      {firstHref !== undefined && <TextLink href={firstHref}>First page</TextLink>}
      {nextHref !== undefined && (
        <TextLink href={nextHref} data-testid={nextTestId}>
          Next page
        </TextLink>
      )}
    </div>
  );
}
