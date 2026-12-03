import { TextLink } from "@/components/text-link";
import { Badge } from "@/components/ui/badge";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import type { NodeHeartbeatState, NodeHistoryPoint, NodeList, NodeSample, NodeStatus } from "@/lib/api";
import { formatBytes, formatCount, formatPercent, formatUtc } from "@/lib/format";
import { nodesHash } from "@/lib/routes";
import { useLiveNodes } from "@/lib/use-live-nodes";

// A page of the worker nodes, each with its heartbeat, its latest metrics sample and a chart of its last 24 hours,
// kept live while the page is open. Only worker nodes send heartbeats and have a concurrency. The pages are the
// store's node records, kept after their nodes stop, so a page can list few nodes, none even, while more follow.
export function NodesPage({ after }: { after: string | undefined }) {
  const { nodes: data, error, loading } = useLiveNodes(after);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Nodes</h1>
      {error && (
        <p role="status" data-testid="nodes-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {error.message}
        </p>
      )}
      {data === null ? (
        loading && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading…
          </p>
        )
      ) : (
        <>
          {data.nodes.length === 0 ? (
            <p role="status" data-testid="nodes-empty" className="text-sm text-muted-foreground">
              {data.next !== null
                ? "No node of this page has sent a heartbeat or a metrics sample in the last 24 hours; the next page may hold some."
                : after === undefined
                  ? "No node has sent a heartbeat or a metrics sample in the last 24 hours."
                  : "No more nodes follow."}
            </p>
          ) : (
            <NodesContent list={data} />
          )}
          {(after !== undefined || data.next !== null) && (
            <div role="group" aria-label="Pages of nodes" className="flex flex-wrap gap-4 text-sm">
              {after !== undefined && <TextLink href={nodesHash()}>First page</TextLink>}
              {data.next !== null && (
                <TextLink href={nodesHash(data.next)} data-testid="nodes-next">
                  Next page
                </TextLink>
              )}
            </div>
          )}
        </>
      )}
    </>
  );
}

function NodesContent({ list }: { list: NodeList }) {
  return (
    <>
      <p className="text-sm text-muted-foreground">
        Every running node takes a sample of itself every {list.sampleIntervalSeconds} s; the figures are its latest. Only
        nodes with the worker send heartbeats and run jobs.
      </p>
      <Table data-testid="nodes-table">
        <TableCaption className="sr-only">Nodes, with their heartbeats and latest metrics</TableCaption>
        <TableHeader>
          <TableRow>
            <TableHead scope="col">Node</TableHead>
            <TableHead scope="col">Heartbeat</TableHead>
            <TableHead scope="col">Concurrency</TableHead>
            <TableHead scope="col">In flight</TableHead>
            <TableHead scope="col">CPU</TableHead>
            <TableHead scope="col">Working set</TableHead>
            <TableHead scope="col">GC heap</TableHead>
            <TableHead scope="col">Thread-pool queue</TableHead>
            <TableHead scope="col">Worker utilisation</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {list.nodes.map((node) => (
            <NodeRow key={node.node} node={node} list={list} />
          ))}
        </TableBody>
      </Table>
      {list.nodes.map((node) => (
        <NodeHistory key={node.node} node={node} list={list} />
      ))}
    </>
  );
}

const heartbeatText: Record<NodeHeartbeatState, string> = {
  alive: "Alive",
  lost: "Lost",
  stopped: "Stopped",
};

const heartbeatStyle: Record<NodeHeartbeatState, string> = {
  alive: "border-success/50 text-success",
  lost: "border-destructive/50 text-destructive",
  stopped: "border-border text-muted-foreground",
};

// Figures older than this many sample intervals are shown as the node's last, not as current: a node without the
// worker sends no heartbeat to say it went away.
const staleIntervals = 3;

function NodeRow({ node, list }: { node: NodeStatus; list: NodeList }) {
  const latest = node.latest;
  const stale = latest !== null && Date.parse(list.at) - Date.parse(latest.takenAt) > staleIntervals * list.sampleIntervalSeconds * 1000;
  return (
    <TableRow data-node={node.node} data-worker={node.worker ? "yes" : "no"} data-stale={stale ? "yes" : "no"} className={stale ? "text-muted-foreground" : undefined}>
      <TableHead scope="row" className="font-medium break-all whitespace-normal">
        <span className="flex flex-col gap-1">
          {node.node}
          {latest !== null && (
            <span className="text-xs font-normal text-muted-foreground">
              {stale ? "Last sample " : "Sampled "}
              <time dateTime={latest.takenAt}>{formatUtc(latest.takenAt)}</time>
            </span>
          )}
        </span>
      </TableHead>
      <TableCell data-heartbeat={node.heartbeat?.state ?? "none"}>
        {node.heartbeat === null ? (
          <span className="text-muted-foreground">No worker</span>
        ) : (
          <span className="flex flex-col gap-1">
            <Badge variant="outline" className={heartbeatStyle[node.heartbeat.state]}>
              {heartbeatText[node.heartbeat.state]}
            </Badge>
            <time dateTime={node.heartbeat.lastAt} className="text-xs text-muted-foreground">
              {formatUtc(node.heartbeat.lastAt)}
            </time>
          </span>
        )}
      </TableCell>
      <Figure name="concurrency" value={latest?.concurrency ?? null} text={(n) => formatCount(n)} none={latest ? "No worker" : "—"} />
      <Figure name="in-flight" value={latest?.inFlight ?? null} text={(n) => formatCount(n)} />
      <Figure name="cpu" value={latest?.cpu ?? null} text={formatPercent} />
      <Figure name="working-set" value={latest?.workingSet ?? null} text={formatBytes} />
      <Figure name="gc-heap" value={latest?.gcHeap ?? null} text={formatBytes} />
      <Figure name="thread-pool-queue" value={latest?.threadPoolQueue ?? null} text={(n) => formatCount(n)} />
      <Figure
        name="worker-utilisation"
        value={latest?.workerUtilisation ?? null}
        text={formatPercent}
        none={latest ? "No worker" : "—"}
      />
    </TableRow>
  );
}

// A latest figure; a node with no sample in the last 24 hours shows a dash.
function Figure({ name, value, text, none = "—" }: { name: string; value: number | null; text: (n: number) => string; none?: string }) {
  return (
    <TableCell className="tabular-nums" data-figure={name} data-value={value ?? ""}>
      {value === null ? <span className="text-muted-foreground">{none}</span> : text(value)}
    </TableCell>
  );
}

interface Metric {
  name: string;
  label: string;
  value: (point: NodeHistoryPoint) => number | null;
  latest: (sample: NodeSample) => number | null;
  text: (n: number) => string;
  // A share is charted from 0 to 1; any other figure from 0 to its highest point.
  share: boolean;
}

const metrics: Metric[] = [
  { name: "cpu", label: "CPU", value: (p) => p.cpu, latest: (s) => s.cpu, text: formatPercent, share: true },
  { name: "working-set", label: "Working set", value: (p) => p.workingSet, latest: (s) => s.workingSet, text: formatBytes, share: false },
  { name: "gc-heap", label: "GC heap", value: (p) => p.gcHeap, latest: (s) => s.gcHeap, text: formatBytes, share: false },
  {
    name: "thread-pool-queue",
    label: "Thread-pool queue",
    value: (p) => p.threadPoolQueue,
    latest: (s) => s.threadPoolQueue,
    text: (n) => formatCount(Math.round(n)),
    share: false,
  },
  {
    name: "in-flight",
    label: "In flight",
    value: (p) => p.inFlight,
    latest: (s) => s.inFlight,
    text: (n) => formatCount(Math.round(n * 10) / 10),
    share: false,
  },
  {
    name: "worker-utilisation",
    label: "Worker utilisation",
    value: (p) => p.workerUtilisation,
    latest: (s) => s.workerUtilisation,
    text: formatPercent,
    share: true,
  },
];

function NodeHistory({ node, list }: { node: NodeStatus; list: NodeList }) {
  const id = `history-${list.nodes.indexOf(node)}`;
  const shown = node.worker ? metrics : metrics.filter((metric) => metric.name !== "worker-utilisation" && metric.name !== "in-flight");
  return (
    <section aria-labelledby={id} data-testid="node-history" data-node={node.node} data-points={node.history.length} className="flex flex-col gap-3">
      <h2 id={id} className="text-lg font-medium break-all">
        {node.node}: the last 24 hours
      </h2>
      {node.history.length === 0 ? (
        <p className="text-sm text-muted-foreground">No sample in the last 24 hours.</p>
      ) : (
        <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
          {shown.map((metric) => (
            <Chart key={metric.name} metric={metric} node={node} list={list} />
          ))}
        </div>
      )}
    </section>
  );
}

const width = 300;
const height = 80;

// One figure over the 24 hours before the list was read, as a line broken where a step has no samples.
function Chart({ metric, node, list }: { metric: Metric; node: NodeStatus; list: NodeList }) {
  const end = Date.parse(list.at);
  const start = end - list.historySeconds * 1000;
  const stepMs = list.stepSeconds * 1000;
  // A node's clock may run a little ahead of the serving node's, so a point past the end is drawn at the end.
  const points = node.history
    .map((point) => ({ at: Math.min(Date.parse(point.at), end), value: metric.value(point) }))
    .filter((point): point is { at: number; value: number } => point.value !== null && point.at >= start);
  const highest = points.reduce((max, point) => Math.max(max, point.value), 0);
  const top = metric.share ? 1 : highest > 0 ? highest : 1;
  const x = (at: number) => ((at - start) / (end - start)) * width;
  const y = (value: number) => height - (value / top) * height;

  // Steps a sample interval apart, or more when samples are rarer than steps, are joined; a longer gap breaks the line.
  const joined = Math.max(1, Math.ceil((list.sampleIntervalSeconds * 1000) / stepMs));
  const segments: { x: number; y: number }[][] = [];
  points.forEach((point, i) => {
    if (i === 0 || Math.floor(point.at / stepMs) - Math.floor(points[i - 1].at / stepMs) > joined) {
      segments.push([]);
    }

    segments[segments.length - 1].push({ x: x(point.at), y: y(point.value) });
  });

  const latest = node.latest === null ? null : metric.latest(node.latest);
  const summary =
    points.length === 0
      ? `${metric.label}: no sample in the last 24 hours.`
      : `${metric.label} over the last 24 hours: latest ${latest === null ? "none" : metric.text(latest)}, highest ${metric.text(highest)}.`;

  return (
    <figure className="flex flex-col gap-1 rounded-xl border p-3" data-chart={metric.name}>
      <figcaption className="flex justify-between gap-2 text-sm">
        <span className="font-medium">{metric.label}</span>
        <span className="text-muted-foreground tabular-nums">{latest === null ? "—" : metric.text(latest)}</span>
      </figcaption>
      <svg viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none" role="img" aria-label={summary} className="h-20 w-full text-primary">
        <line x1={0} y1={height} x2={width} y2={height} className="stroke-border" strokeWidth={1} vectorEffect="non-scaling-stroke" />
        {segments.map((segment, i) =>
          segment.length === 1 ? (
            <circle key={i} cx={segment[0].x} cy={segment[0].y} r={1.5} fill="currentColor" />
          ) : (
            <polyline
              key={i}
              points={segment.map((p) => `${p.x.toFixed(1)},${p.y.toFixed(1)}`).join(" ")}
              fill="none"
              stroke="currentColor"
              strokeWidth={1.5}
              vectorEffect="non-scaling-stroke"
            />
          ),
        )}
      </svg>
      <p className="flex justify-between text-xs text-muted-foreground">
        <span>24 h ago</span>
        <span>{metric.share ? "0–100%" : `0–${metric.text(top)}`}</span>
        <span>now</span>
      </p>
    </figure>
  );
}
