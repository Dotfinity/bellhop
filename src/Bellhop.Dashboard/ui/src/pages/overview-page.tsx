import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { jobStates, type Overview } from "@/lib/api";
import { formatCount, formatUtc, stateLabel } from "@/lib/format";

// REQ-307: job counts by state, throughput, failures and worker nodes, as the store last reported them.
export function OverviewPage({ overview }: { overview: Overview | null }) {
  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Overview</h1>
      {overview === null ? (
        <p className="text-sm text-muted-foreground" role="status">
          Loading…
        </p>
      ) : (
        <OverviewContent overview={overview} />
      )}
    </>
  );
}

function OverviewContent({ overview }: { overview: Overview }) {
  const minutes = overview.recent.seconds / 60;
  const window = minutes === 1 ? "the last minute" : `the last ${minutes} minutes`;
  return (
    <>
      <section aria-labelledby="states-heading" className="flex flex-col gap-3">
        <h2 id="states-heading" className="text-lg font-medium">
          Jobs by state
        </h2>
        <ul className="grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-5">
          {jobStates.map((state) => (
            <li key={state}>
              <Card className="gap-1 py-4" data-state={state}>
                <CardHeader className="px-4">
                  <CardTitle className="text-sm font-medium text-muted-foreground">{stateLabel(state)}</CardTitle>
                </CardHeader>
                <CardContent className="px-4 text-2xl font-semibold tabular-nums" data-count={overview.counts[state]}>
                  {formatCount(overview.counts[state])}
                </CardContent>
              </Card>
            </li>
          ))}
        </ul>
      </section>

      <section aria-labelledby="recent-heading" className="flex flex-col gap-3">
        <h2 id="recent-heading" className="text-lg font-medium">
          In {window}
        </h2>
        <dl className="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div className="flex flex-col gap-1 rounded-xl border bg-card px-4 py-4 shadow-sm" data-testid="throughput">
            <dt className="text-sm text-muted-foreground">Throughput: jobs that succeeded</dt>
            <dd className="text-2xl font-semibold tabular-nums" data-count={overview.recent.succeeded}>
              {formatCount(overview.recent.succeeded)}
            </dd>
          </div>
          <div className="flex flex-col gap-1 rounded-xl border bg-card px-4 py-4 shadow-sm" data-testid="failures">
            <dt className="text-sm text-muted-foreground">Failures: attempts that failed</dt>
            <dd className="text-2xl font-semibold tabular-nums" data-count={overview.recent.failedAttempts}>
              {formatCount(overview.recent.failedAttempts)}
            </dd>
          </div>
        </dl>
      </section>

      <section aria-labelledby="nodes-heading" className="flex flex-col gap-3">
        <h2 id="nodes-heading" className="text-lg font-medium">
          Worker nodes
        </h2>
        {overview.nodes.length === 0 ? (
          <p className="text-sm text-muted-foreground" data-testid="no-nodes">
            No worker node has sent a heartbeat to this store.
          </p>
        ) : (
          <ul className="flex flex-col gap-2" data-testid="nodes">
            {overview.nodes.map((node) => (
              <li
                key={node.node}
                data-node={node.node}
                data-alive={node.alive}
                className="flex flex-wrap items-center gap-x-3 gap-y-1 rounded-lg border px-4 py-3"
              >
                <span className="font-medium break-all">{node.node}</span>
                <Badge
                  variant="outline"
                  className={node.alive ? "border-success/50 text-success" : "border-destructive/50 text-destructive"}
                >
                  {node.alive ? "Alive" : "Lost"}
                </Badge>
                <span className="text-sm text-muted-foreground">Last heartbeat {formatUtc(node.lastHeartbeatAt)}</span>
              </li>
            ))}
          </ul>
        )}
      </section>
    </>
  );
}
