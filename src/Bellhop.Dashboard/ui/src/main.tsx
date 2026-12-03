import { StrictMode, useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { Shell } from "@/components/shell";
import { TextLink } from "@/components/text-link";
import { useLiveOverview } from "@/lib/live";
import { useAccess } from "@/lib/use-access";
import { refreshKey } from "@/lib/refreshed";
import { navHref, parseRoute, type Route } from "@/lib/routes";
import { ApiKeysPage } from "@/pages/api-keys-page";
import { DeadLettersPage } from "@/pages/dead-letters-page";
import { JobPage } from "@/pages/job-page";
import { JobsPage } from "@/pages/jobs-page";
import { LaunchPage } from "@/pages/launch-page";
import { NodesPage } from "@/pages/nodes-page";
import { NotificationsPage } from "@/pages/notifications-page";
import { OverviewPage } from "@/pages/overview-page";
import { QueuesPage } from "@/pages/queues-page";
import { RecurringJobPage } from "@/pages/recurring-job-page";
import { RecurringPage } from "@/pages/recurring-page";
import { TagsPage } from "@/pages/tags-page";
import { ThrottlesPage } from "@/pages/throttles-page";
import "./index.css";

// Only fragments that start with "#/" name a page; any other is an anchor within the page shown.
function routeHash(): string {
  return window.location.hash.startsWith("#/") ? window.location.hash : "#/";
}

function title(route: Route): string {
  switch (route.page) {
    case "overview":
      return "Overview · Bellhop";
    case "jobs":
      return "Jobs · Bellhop";
    case "job":
      return `Job ${route.id} · Bellhop`;
    case "recurring":
      return "Recurring jobs · Bellhop";
    case "recurringJob":
      return `${route.name} · Recurring jobs · Bellhop`;
    case "deadLetters":
      return "Dead letters · Bellhop";
    case "tags":
      return "Tags · Bellhop";
    case "queues":
      return "Queues · Bellhop";
    case "throttles":
      return "Throttles · Bellhop";
    case "nodes":
      return "Nodes · Bellhop";
    case "notifications":
      return "Notifications · Bellhop";
    case "apiKeys":
      return "API keys · Bellhop";
    case "launch":
      return "Launch a job · Bellhop";
    default:
      return "Page not found · Bellhop";
  }
}

// Another page, or another job or recurring job, is a new place to read from the top; new filters on the same list
// are not.
function place(route: Route): string {
  switch (route.page) {
    case "job":
      return `job:${route.id}`;
    case "recurringJob":
      return `recurringJob:${route.name}`;
    default:
      return route.page;
  }
}

function App() {
  const [hash, setHash] = useState(routeHash);
  const live = useLiveOverview();
  const access = useAccess();
  const route = parseRoute(hash);
  const refresh = refreshKey(live.overview);

  useEffect(() => {
    const follow = () => {
      const next = window.location.hash;
      setHash((shown) => (next === "" ? "#/" : next.startsWith("#/") ? next : shown));
    };
    window.addEventListener("hashchange", follow);
    return () => window.removeEventListener("hashchange", follow);
  }, []);

  const shownPlace = useRef(place(route));
  const shownHash = useRef(hash);
  useEffect(() => {
    document.title = title(route);
    const next = place(route);
    // Within one page, focus stays where it was unless the element that had it went away, as a paging link does.
    const lost = document.activeElement === null || document.activeElement === document.body;
    if (next !== shownPlace.current || (hash !== shownHash.current && lost)) {
      document.getElementById("main")?.focus();
    }

    shownPlace.current = next;
    shownHash.current = hash;
  });

  return (
    <Shell
      current={navHref(route)}
      apiKeys={access?.apiKeys === true}
      worker={live.overview?.worker ?? null}
      transport={live.transport}
      error={live.error}
    >
      {route.page === "overview" ? (
        <OverviewPage overview={live.overview} refresh={refresh} />
      ) : route.page === "jobs" ? (
        <JobsPage overview={live.overview} filters={route.filters} refresh={refresh} />
      ) : route.page === "job" ? (
        <JobPage key={route.id} id={route.id} />
      ) : route.page === "recurring" ? (
        <RecurringPage after={route.after} refresh={refresh} />
      ) : route.page === "recurringJob" ? (
        <RecurringJobPage key={route.name} name={route.name} refresh={refresh} />
      ) : route.page === "deadLetters" ? (
        <DeadLettersPage overview={live.overview} filters={route.filters} refresh={refresh} />
      ) : route.page === "tags" ? (
        <TagsPage after={route.after} />
      ) : route.page === "queues" ? (
        <QueuesPage after={route.after} overview={live.overview} refresh={refresh} />
      ) : route.page === "throttles" ? (
        <ThrottlesPage after={route.after} refresh={refresh} />
      ) : route.page === "nodes" ? (
        <NodesPage key={route.after ?? ""} after={route.after} />
      ) : route.page === "notifications" ? (
        <NotificationsPage refresh={refresh} />
      ) : route.page === "apiKeys" ? (
        <ApiKeysPage after={route.after} />
      ) : route.page === "launch" ? (
        <LaunchPage />
      ) : (
        <>
          <h1 className="text-2xl font-semibold tracking-tight">Page not found</h1>
          <p>
            The dashboard has no page at this address. <TextLink href="#/">Go to the overview</TextLink>
          </p>
        </>
      )}
    </Shell>
  );
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
