import { useEffect, useState } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { LeftNotice } from "@/components/left-notice";
import { OperateNote } from "@/components/operate-note";
import { WarningBanner } from "@/components/warning-banner";
import { Badge } from "@/components/ui/badge";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import {
  fetchNotifications,
  notificationsUrl,
  type NotificationDelivery,
  type NotificationRule,
  type Notifications,
} from "@/lib/api";
import { deliveryStateLabel, formatCount, formatDuration, formatUtc, originLabel, plural, triggerLabel } from "@/lib/format";
import { pollIntervalMs } from "@/lib/live";
import { canOperate, sendNotificationTest } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { useAccess } from "@/lib/use-access";
import { type ActionMessage, useAction } from "@/lib/use-action";
import { useLastAction } from "@/lib/use-last-action";
import { useReread } from "@/lib/use-reread";
import { cn } from "@/lib/utils";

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

// Who holds the notification lease, the rules its holder published to the store (the rules the alerts node
// evaluates, whichever node serves this page) with a send test action each, and the latest deliveries.
export function NotificationsPage({ refresh }: { refresh: string }) {
  const tick = useTick();
  const [key, reread] = useReread(refresh);
  const access = useAccess();
  const operate = canOperate(access);
  const { data, error, loading } = useRefreshed(notificationsUrl, fetchNotifications, `${key}|${tick}`);
  const [last, done] = useLastAction(reread);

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
              the rules and sends the deliveries. The lease ends at {formatUtc(data.lease.expiresAt)} unless the node renews it.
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
              <OperateNote access={access} />
              <LeftNotice
                last={last}
                listed={(name) => data.published?.rules.some((rule) => rule.name === name) ?? false}
                leftText={(name) => `Rule ${name} is no longer published.`}
              />
              {/* Three columns, the cooldown under the trigger and send test under the channel, so the table fits a
                  360 px screen without scrolling sideways. */}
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
                    <RuleRow
                      key={rule.name}
                      rule={rule}
                      operate={operate}
                      leaseHeld={data.lease !== null}
                      onDone={done(rule.name)}
                    />
                  ))}
                </TableBody>
              </Table>
            </>
          )}
          <Deliveries
            id="failed-deliveries"
            title="Failed deliveries"
            caption="The newest failed notification deliveries, with why the last attempt failed"
            deliveries={data.failed}
            emptyText="No notification delivery has failed."
          />
          <Deliveries
            id="recent-deliveries"
            title="Recent deliveries"
            caption="The newest notification deliveries of every state"
            deliveries={data.deliveries}
            emptyText="No notification delivery is stored."
          />
        </>
      )}
    </>
  );
}

// The answer is the pending delivery, which only the lease holder sends; the lists below show how that went.
function testRequestedText(delivery: NotificationDelivery, leaseHeld: boolean): string {
  if (delivery.state !== "pending") {
    return `Test delivery ${delivery.id} is ${deliveryStateLabel(delivery.state).toLowerCase()}.`;
  }

  return leaseHeld
    ? `Test delivery ${delivery.id} is pending: the node that holds the notification lease sends it through the rule's channel.`
    : `Test delivery ${delivery.id} is pending, but no node holds the notification lease, so it is sent only once one does.`;
}

function SendTest({ rule, leaseHeld, onDone }: { rule: string; leaseHeld: boolean; onDone: (message: ActionMessage) => void }) {
  const action = useAction(onDone);
  return (
    <div className="mt-1 flex flex-col items-start gap-2">
      <ActionButton
        variant="outline"
        size="sm"
        busy={action.busy}
        target={rule}
        onClick={() => void action.run(() => sendNotificationTest(rule), (r) => testRequestedText(r.delivery, leaseHeld))}
      >
        Send test
      </ActionButton>
      <ActionMessageView message={action.message} ref={action.messageRef} />
    </div>
  );
}

const deliveryTones: Record<string, string> = {
  sent: "border-success/50 text-success",
  failed: "border-destructive/50 text-destructive",
  pending: "border-warning/50 text-warning",
};

function attemptsText(attempts: number): string {
  return attempts === 0 ? "No attempt yet" : `${formatCount(attempts)} ${plural(attempts, "attempt", "attempts")}`;
}

function Deliveries({
  id,
  title,
  caption,
  deliveries,
  emptyText,
}: {
  id: string;
  title: string;
  caption: string;
  deliveries: NotificationDelivery[];
  emptyText: string;
}) {
  return (
    <section aria-labelledby={`${id}-heading`} data-testid={id} className="flex flex-col gap-3">
      <h2 id={`${id}-heading`} className="text-lg font-medium">
        {title}
      </h2>
      {deliveries.length === 0 ? (
        <p role="status" data-testid={`${id}-empty`} className="text-sm text-muted-foreground">
          {emptyText}
        </p>
      ) : (
        // Three columns, as the rules, so the list fits a 360 px screen without scrolling sideways.
        <Table>
          <TableCaption className="sr-only">{caption}</TableCaption>
          <TableHeader>
            <TableRow>
              <TableHead scope="col">Delivery</TableHead>
              <TableHead scope="col">State</TableHead>
              <TableHead scope="col">Written</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {deliveries.map((delivery) => (
              <DeliveryRow key={delivery.id} delivery={delivery} />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  );
}

// Every value is the store's text, shown as text: a subject or error can hold anything a job or a channel gave.
function DeliveryRow({ delivery }: { delivery: NotificationDelivery }) {
  return (
    <TableRow
      data-delivery={delivery.id}
      data-delivery-rule={delivery.rule}
      data-state={delivery.state}
      data-test={delivery.isTest ? "true" : "false"}
      className="align-top"
    >
      <TableHead scope="row" className="h-auto py-2 align-top font-medium whitespace-normal">
        <div className="flex flex-col items-start gap-1">
          <span className="break-all" data-testid="delivery-rule">
            {delivery.rule}
          </span>
          <span className="text-xs font-normal text-muted-foreground" data-testid="delivery-id">
            Delivery {delivery.id}
          </span>
          <span className="font-normal break-all" data-testid="delivery-subject">
            Subject {delivery.subject}
          </span>
          {(delivery.isTest || delivery.isDigest) && (
            <div className="flex flex-wrap gap-1">
              {delivery.isTest && (
                <Badge variant="outline" data-testid="delivery-test">
                  Test
                </Badge>
              )}
              {delivery.isDigest && (
                <Badge variant="outline" data-testid="delivery-digest">
                  Digest
                </Badge>
              )}
            </div>
          )}
        </div>
      </TableHead>
      <TableCell className="align-top whitespace-normal">
        <div className="flex flex-col items-start gap-1">
          <Badge
            variant="outline"
            className={cn("whitespace-normal", deliveryTones[delivery.state])}
            data-testid="delivery-state"
          >
            {deliveryStateLabel(delivery.state)}
          </Badge>
          <span className="text-muted-foreground" data-testid="delivery-attempts" data-attempts={delivery.attempts}>
            {attemptsText(delivery.attempts)}
          </span>
          {delivery.nextAttemptAt !== null && (
            <span className="text-muted-foreground" data-testid="delivery-next">
              Next attempt at {formatUtc(delivery.nextAttemptAt)}
            </span>
          )}
          {delivery.lastError !== null && (
            <span className="wrap-anywhere" data-testid="delivery-error">
              {delivery.lastError}
            </span>
          )}
        </div>
      </TableCell>
      <TableCell className="align-top whitespace-normal">
        <div className="flex flex-col gap-1 text-muted-foreground">
          <span data-testid="delivery-created">Created {formatUtc(delivery.createdAt)}</span>
          <span data-testid="delivery-updated">Updated {formatUtc(delivery.updatedAt)}</span>
          <span className="break-all" data-testid="delivery-node">
            By node {delivery.node}
          </span>
        </div>
      </TableCell>
    </TableRow>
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

function RuleRow({
  rule,
  operate,
  leaseHeld,
  onDone,
}: {
  rule: NotificationRule;
  operate: boolean;
  leaseHeld: boolean;
  onDone: (message: ActionMessage) => void;
}) {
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
          {operate && <SendTest rule={rule.name} leaseHeld={leaseHeld} onDone={onDone} />}
        </div>
      </TableCell>
    </TableRow>
  );
}
