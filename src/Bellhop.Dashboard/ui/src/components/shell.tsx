import type { MouseEvent, ReactNode } from "react";
import { NoWorkerBanner } from "@/components/no-worker-banner";
import { ThemeSwitch } from "@/components/theme-switch";
import type { WorkerStatus } from "@/lib/api";
import { pollIntervalMs, type Transport } from "@/lib/live";
import { useTheme } from "@/lib/theme";

// The pages the shell links to. Links are fragments of this one page, so they work under any path base.
export const pages = [
  { href: "#/", label: "Overview" },
  { href: "#/jobs", label: "Jobs" },
  { href: "#/recurring", label: "Recurring" },
  { href: "#/dead-letters", label: "Dead letters" },
  { href: "#/tags", label: "Tags" },
  { href: "#/queues", label: "Queues" },
  { href: "#/throttles", label: "Throttles" },
  { href: "#/nodes", label: "Nodes" },
  { href: "#/notifications", label: "Notifications" },
  { href: "#/launch", label: "Launch" },
] as const;

// Linked only where the dashboard accepts API keys; the page itself is still reached by its address, to revoke old keys.
const apiKeysPage = { href: "#/api-keys", label: "API keys" } as const;

const transportText: Record<Transport, string> = {
  connecting: "Connecting…",
  stream: "Live",
  polling: `Live, refreshed every ${pollIntervalMs / 1000} s`,
};

// The fragment names the page shown, so the skip link moves focus without changing it.
function skipToMain(event: MouseEvent<HTMLAnchorElement>) {
  event.preventDefault();
  document.getElementById("main")?.focus();
}

interface ShellProps {
  // The nav link of the page shown, or null when the address names no page.
  current: string | null;
  // Whether the dashboard accepts API keys, so the navigation links to their page.
  apiKeys: boolean;
  worker: WorkerStatus | null;
  transport: Transport;
  error: string | null;
  children: ReactNode;
}

export function Shell({ current, apiKeys, worker, transport, error, children }: ShellProps) {
  const [theme, setTheme] = useTheme();
  const linked = apiKeys ? [...pages, apiKeysPage] : pages;

  return (
    <div className="min-h-screen" data-transport={transport}>
      <a
        href="#main"
        onClick={skipToMain}
        className="sr-only focus:not-sr-only focus:absolute focus:top-4 focus:left-4 focus:z-50 focus:rounded-md focus:bg-background focus:px-3 focus:py-2 focus:ring-2 focus:ring-ring"
      >
        Skip to content
      </a>
      <header className="border-b">
        <div className="mx-auto flex max-w-6xl flex-wrap items-center gap-x-6 gap-y-3 px-4 py-3">
          <span className="text-lg font-semibold tracking-tight">Bellhop</span>
          <nav aria-label="Dashboard pages" className="flex flex-1 flex-wrap gap-1">
            {linked.map((page) => (
              <a
                key={page.href}
                href={page.href}
                aria-current={page.href === current ? "page" : undefined}
                className="rounded-md px-3 py-1.5 text-sm font-medium hover:bg-accent focus-visible:outline-2 focus-visible:outline-ring aria-[current=page]:bg-secondary"
              >
                {page.label}
              </a>
            ))}
          </nav>
          <p className="text-sm text-muted-foreground" data-testid="transport">
            {transportText[transport]}
          </p>
          <ThemeSwitch theme={theme} onChange={setTheme} />
        </div>
      </header>
      <main id="main" tabIndex={-1} className="mx-auto flex max-w-6xl flex-col gap-6 px-4 py-6 focus:outline-none">
        {worker && <NoWorkerBanner worker={worker} />}
        {error && (
          <p role="status" className="rounded-md border px-4 py-3 text-sm" data-testid="update-error">
            {error}
          </p>
        )}
        {children}
      </main>
    </div>
  );
}
