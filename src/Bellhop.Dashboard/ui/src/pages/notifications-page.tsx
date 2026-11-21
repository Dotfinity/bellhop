import { useEffect, useState } from "react";
import { WarningBanner } from "@/components/warning-banner";
import { Badge } from "@/components/ui/badge";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { fetchNotifications, notificationsUrl, type NotificationRule, type Notifications } from "@/lib/api";
import { formatCount, formatDuration, formatUtc, originLabel, triggerLabel } from "@/lib/format";
import { pollIntervalMs } from "@/lib/live";
import { useRefreshed } from "@/lib/refreshed";

export const noLeaseTitle =
  "No node with the alerts registration holds the notification lease, so no notification rule is evaluated.";

export const nothingPublishedText = "No node with the alerts registration has published notification rules to this store.";

type Published = NonNullable<Notifications["published"]>;

// Only rules that exist and go unevaluated warrant the warning: a deployment that uses no alerts gets a plain notice.
function noLeaseDetail(published: Published): string {
  return `Node ${published.node}, the last to hold the lease, published the rules below at ${formatUtc(published.at)}. They are not evaluated until a node with AddAlerts() and rules runs.`;
}

// The lease and the rules change without any job changing, which is all the overview's refresh follows, so the page
// also reads them again on the polling interval: a lease that expires shows as such within one interval.
function useTick(): number {
  const [tick, setTick] = useState(0);
  useEffect(() => {
    const timer = window.setInterval(() => setTick((n) => n + 1), pollIntervalMs);
    return () => window.clearInterval(timer);
  }, []);
  return tick;
}

// Who holds the notification lease, and the rules its holder published to the store: the rules the alerts node
// evaluates, whichever node serves this page. Read-only.
export function NotificationsPage({ refresh }: { refresh: string }) {
  const tick = useTick();
  const { data, error, loading } = useRefreshed(notificationsUrl, fetchNotifications, `${refresh}|${tick}`);

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">Notifications</h1>
      {error && (
        <p role="status" data-testid="notifications-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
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
          {data.lease !== null && (
            <p data-testid="lease" data-node={data.lease.node} className="rounded-md border px-4 py-3 text-sm">
              Node <strong className="break-all">{data.lease.node}</strong> holds the notification lease, so it evaluates
              the rules. The lease ends at {formatUtc(data.lease.expiresAt)} unless the node renews it.
            </p>
          )}
          {data.published === null ? (
            <p role="status" data-testid="notification-rules-empty" className="rounded-md border px-4 py-3 text-sm">
              {nothingPublishedText}
            </p>
          ) : data.published.rules.length === 0 ? (
            <p role="status" data-testid="notification-rules-empty" className="rounded-md border px-4 py-3 text-sm">
              Node <strong className="break-all">{data.published.node}</strong> published no notification rule at{" "}
              {formatUtc(data.published.at)}.
            </p>
          ) : (
            <>
              {data.lease === null && (
                <WarningBanner testId="no-lease-banner" title={noLeaseTitle}>
                  <p data-testid="no-lease-detail">{noLeaseDetail(data.published)}</p>
                </WarningBanner>
              )}
              <p data-testid="published" data-node={data.published.node} className="text-sm">
                Published by node <strong className="break-all">{data.published.node}</strong> at{" "}
                {formatUtc(data.published.at)}.
              </p>
              {/* Three columns, the cooldown under the trigger, so the table fits a 360 px screen without scrolling sideways. */}
              <Table data-testid="notification-rules">
                <TableCaption className="sr-only">Notification rules, with what each watches and whom it notifies</TableCaption>
                <TableHeader>
                  <TableRow>
                    <TableHead scope="col">Rule</TableHead>
                    <TableHead scope="col">Trigger</TableHead>
                    <TableHead scope="col">Channel</TableHead>
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {data.published.rules.map((rule) => (
                    <RuleRow key={rule.name} rule={rule} />
                  ))}
                </TableBody>
              </Table>
            </>
          )}
        </>
      )}
    </>
  );
}

function percent(fraction: number): string {
  return `${Number((fraction * 100).toFixed(2))}%`;
}

// The settings the rule's trigger reads, each worded as that trigger uses them.
function settings(rule: NotificationRule): string[] {
  const { threshold, window: span, tolerance } = rule;
  switch (rule.trigger) {
    case "repeatedFailures":
      return threshold === null ? [] : [`When attempt ${formatCount(threshold)} fails`];
    case "failureRate":
      return [
        ...(threshold === null ? [] : [`Above ${percent(threshold)} of attempts failed`]),
        ...(span === null ? [] : [`Over ${formatDuration(span)}`]),
      ];
    case "queueDepth":
      return threshold === null ? [] : [`Above ${formatCount(threshold)} enqueued jobs`];
    case "recurringLate":
      return tolerance === null ? [] : [`Late by more than ${formatDuration(tolerance)}`];
    case "throttleStarved":
      return tolerance === null ? [] : [`Waiting more than ${formatDuration(tolerance)}`];
    default:
      return [
        ...(threshold === null ? [] : [`Threshold ${threshold}`]),
        ...(span === null ? [] : [`Window ${formatDuration(span)}`]),
        ...(tolerance === null ? [] : [`Tolerance ${formatDuration(tolerance)}`]),
      ];
  }
}

function RuleRow({ rule }: { rule: NotificationRule }) {
  return (
    <TableRow
      data-rule={rule.name}
      data-trigger={rule.trigger}
      data-origin={rule.origin}
      data-overrides={rule.overridesConfiguration ? "true" : "false"}
      className="align-top"
    >
      <TableHead scope="row" className="h-auto py-2 align-top font-medium whitespace-normal">
        <div className="flex flex-col items-start gap-1">
          <span className="break-all">{rule.name}</span>
          <span className="text-xs font-normal text-muted-foreground" data-testid="rule-origin">
            {originLabel(rule.origin)}
          </span>
          {rule.overridesConfiguration && (
            <Badge variant="outline" className="border-warning/50 whitespace-normal text-warning" data-testid="rule-overrides">
              Replaces the configuration's rule
            </Badge>
          )}
        </div>
      </TableHead>
      <TableCell className="align-top whitespace-normal">
        <div className="flex flex-col gap-1">
          <span data-testid="rule-trigger">{triggerLabel(rule.trigger)}</span>
          {settings(rule).map((setting) => (
            <span key={setting} className="text-muted-foreground" data-testid="rule-setting">
              {setting}
            </span>
          ))}
          <span className="text-muted-foreground" data-testid="rule-cooldown" data-cooldown={rule.cooldown}>
            Cooldown {formatDuration(rule.cooldown)}
          </span>
        </div>
      </TableCell>
      <TableCell className="align-top whitespace-normal">
        <div className="flex flex-col gap-1">
          <span className="break-all" data-testid="rule-channel">
            {rule.channel}
          </span>
          {rule.template === null ? (
            <span className="text-muted-foreground">The channel's own message</span>
          ) : (
            <code className="font-mono text-xs break-all whitespace-pre-wrap" data-testid="rule-template">
              {rule.template}
            </code>
          )}
        </div>
      </TableCell>
    </TableRow>
  );
}
