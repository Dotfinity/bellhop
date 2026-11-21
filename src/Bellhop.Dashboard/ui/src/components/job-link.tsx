import type { ComponentProps, ReactNode } from "react";
import { TextLink } from "@/components/text-link";
import { jobHash } from "@/lib/routes";

interface JobLinkProps extends Omit<ComponentProps<"a">, "href" | "children"> {
  id: string;
  children?: ReactNode;
}

// A job's id as a link to its page, or as text when it is not an id the store gives.
export function JobLink({ id, children, ...props }: JobLinkProps) {
  const href = jobHash(id);
  return href === null ? (
    <span className="break-all">{children ?? id}</span>
  ) : (
    <TextLink href={href} {...props}>
      {children ?? id}
    </TextLink>
  );
}
