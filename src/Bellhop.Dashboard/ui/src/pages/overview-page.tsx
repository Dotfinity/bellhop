import { LeftNotice } from "@/components/left-notice";
import { StoreResetBanner } from "@/components/store-reset-banner";
import { TextLink } from "@/components/text-link";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { fetchStoreReset, jobStates, storeResetUrl, type Overview } from "@/lib/api";
import { formatCount, formatUtc, stateLabel } from "@/lib/format";
import { canOperate } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { useAccess } from "@/lib/use-access";
import { useLastAction } from "@/lib/use-last-action";
import { nodesHash } from "@/lib/routes";
import { useReread } from "@/lib/use-reread";

// Job counts by state, throughput, failures and worker nodes, as the store last reported them, under a warning while
// the store records a reset nobody acknowledged.
export function OverviewPage({ overview, refresh }: { overview: Overview | null; refresh: string }) {
  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Overview</h1>
      <StoreResetNotice refresh={refresh} />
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

// A read that fails shows nothing here: the shell already says when the store cannot be read.
function StoreResetNotice({ refresh }: { refresh: string }) {
  const [key, reread] = useReread(refresh);
  const access = useAccess();
  const { data } = useRefreshed(storeResetUrl, fetchStoreReset, key);
  const [last, done] = useLastAction(reread);
  const reset = data?.reset ?? null;
  const unacknowledged = reset !== null && !reset.acknowledged ? reset : null;

  return (
    <>
      {unacknowledged !== null && (
        <StoreResetBanner key={unacknowledged.resetAt} reset={unacknowledged} operate={canOperate(access)} onDone={done(unacknowledged.resetAt)} />
      )}
      <LeftNotice
        last={last}
        listed={(resetAt) => unacknowledged?.resetAt === resetAt}
        leftText={(resetAt) => `The store reset at ${formatUtc(resetAt)} is no longer shown as unacknowledged.`}
      />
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
            No worker node has sent a heartbeat to this store in the last 24 hours.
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
        {overview.moreNodes && (
          <p className="text-sm" data-testid="more-nodes">
            Only the first {formatCount(overview.nodes.length)} of these worker nodes by id are shown here. The{" "}
            <TextLink href={nodesHash()}>nodes page</TextLink> lists them all, a page at a time.
          </p>
        )}
      </section>
    </>
  );
}
