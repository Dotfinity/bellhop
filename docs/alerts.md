# Alerts

Notification rules are evaluated on nodes with the alerts registration, `AddAlerts`. A rule names a channel, and the channel says where the rule's notifications go.

The registration is separate from the client and the worker, so it can sit on a web node, on a worker node or on a node of its own, and a node-lost alert still fires when the last worker is down. A node without it reads no rule and evaluates none.

A web node that enqueues jobs and alerts, logging its backlog alert at Critical for the log pipeline to page on:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/Alerts.cs#alerts-registration -->
```csharp
bellhop.AddClient().AddAlerts(alerts => alerts
    .AddRule(new NotificationRule
    {
        Name = "backlog",
        Trigger = NotificationTrigger.QueueDepth,
        Threshold = 500,
        Channel = "ops-pager",
        Cooldown = TimeSpan.FromMinutes(30),
    })
    .AddChannel(new NotificationChannel
    {
        Name = "ops-pager",
        Type = NotificationChannelType.Logger,
    }));
```

## Rules and channels in configuration

Rules can also be defined in configuration section `Bellhop:Notifications:Rules`, and channels in `Bellhop:Notifications:Channels`, one entry each, named by its key. Here the configured rules notify a generic webhook, whose host the destination allowlist must permit:

```json
{
  "Bellhop": {
    "DestinationAllowlist": [ "alerts.example.com" ],
    "Notifications": {
      "Rules": {
        "dead-letters": {
          "Trigger": "DeadLettered",
          "Channel": "ops-mail"
        },
        "backlog": {
          "Trigger": "QueueDepth",
          "Threshold": "100",
          "Channel": "ops-mail"
        }
      },
      "Channels": {
        "ops-mail": {
          "Type": "Webhook",
          "Url": "https://alerts.example.com/bellhop/ops-mail"
        }
      }
    }
  }
}
```

`Trigger` and `Channel` are required. `Template` and `Cooldown`, 10 minutes by default, are optional (see [Cooldowns, the cap and digests](#cooldowns-the-cap-and-digests)). Durations are written as `[d.]hh:mm:ss`, such as `00:30:00`.

Each trigger reads its own settings, and a rule sets exactly those:

| Trigger | Settings |
|---|---|
| `RepeatedFailures` | `Threshold`, the attempt number |
| `FailureRate` | `Threshold`, a fraction below 1, with its `Window` |
| `QueueDepth` | `Threshold` |
| `RecurringLate`, `ThrottleStarved` | `Tolerance` |
| `DeadLettered`, `NodeLost` | nothing more |

A setting the trigger does not read, or one Bellhop does not read at all, is an error.

- Rule names ignore case. A rule defined both in code and in configuration is the code's, as a whole: in the example, `backlog` notifies `ops-pager` above 500, not `ops-mail` above 100.
- Rules are not secret: every dashboard viewer sees their settings, templates included. Keep credentials out of them.
- The section is read through `IOptionsMonitor`, so a reload applies at the next check. A reload with an invalid rule is not applied at all and is logged as `NotificationRulesRefused` (event 1043). At start, an invalid rule fails the start.

## The notification lease

Among the running nodes with the alerts registration and at least one rule, one holds the store's notification lease. Only that node evaluates the rules and writes their deliveries.

- The lease lasts `LeaseDuration` and is renewed every `LeaseDuration / 3`.
- The store checks the lease in the same write as each delivery, so a node that paused past its lease and resumes writes nothing.
- A stopping node releases the lease and another takes it at its next check. A crashed node's lease is taken once it has expired.

The holder publishes its rules to the store. The dashboard's Notifications page lists them, with the node that holds the lease, or a warning when none does: then no rule is evaluated anywhere.

<details markdown="1">
<summary>PostgreSQL schema versions, and what nodes of earlier releases do</summary>

On PostgreSQL each part of the notification schema comes with a schema version:

| Schema version | What comes with it |
|---|---|
| 5 | the notification tables |
| 11 | delivery due times and errors |
| 14 | the cooldowns |
| 16 | the rule versions, event marks and failure-rate counts |

With `Bellhop:AutoMigrate` off, a node of this release refuses to start on a schema older than version 19 (see [PostgreSQL](sql-stores.md#postgresql)), so an alerts node never runs without what versions 11, 14 and 16 bring.

Nodes on an older schema, or of an older release:

- A node that runs on version 4, with `Bellhop:AutoMigrate` off during a rolling deploy, starts, but its notification checks fail and log `NotificationCheckFailed` (event 1038) until the migration is applied. Then it takes the lease without a restart.
- Nodes of the release before this one fire only `DeadLettered` rules, for the dead-letters they made themselves while they held the lease, from their own memory, under the same cooldowns.
- Nodes of releases before version 14 create no rule deliveries, so they open no cooldown.

</details>

<details markdown="1">
<summary>Tests that prove this</summary>

Proved by `NotificationDutyTests.OfSeveralAlertsNodes_OneTakesTheLease_AndRenewsItEveryHeartbeatInterval_WhileNoOtherTakesIt`, `NotificationDutyTests.AHolderThatPausesPastTheLease_LosesItToAnotherNode_OnlyOnceLeaseDurationHasPassedSinceItsLastRenewal_AndItsPreparedWriteFails`, `NotificationDutyTests.ANodeWithoutTheAlertsRegistration_RunsNoNotificationCheck_WithOrWithoutTheWorker_WhileAnAlertsNodeBesideItDoes`, `NotificationLeaseStoreTests.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease` and `AlertsTests.TheSnippetAndTheConfigurationOnThePage_LoadBothRules_TheCodesBacklogReplacingTheConfigurations`.

</details>

## Cooldowns, the cap and digests

A rule fires for a subject (see [What each trigger watches](#what-each-trigger-watches)): for `DeadLettered`, the job, by its id. Each firing creates a delivery, and the store decides, in the same lease-checked write, whether it is sent. Each created delivery is logged as `NotificationDeliveryCreated` (1075, Debug).

The cooldowns are kept in the store, so they hold across a lease handover: the next holder suppresses what the last one would have. Test deliveries are outside every cooldown: they are never suppressed and never counted.

### Subject cooldown

The first delivery for a rule and subject is `Pending` and opens that subject's cooldown, for the rule's `Cooldown`. Later firings for the subject within it are recorded as `Suppressed` and extend nothing.

### Rule cooldown and its cap

The first `Pending` delivery of a rule also opens the rule's cooldown, of the same length, which is not restarted while it is open.

Within it at most `Bellhop:NotificationMaxDeliveriesPerCooldown` deliveries are created `Pending`, whatever their subjects: 10 by default, and from 1 to 1000. Later ones are `Suppressed` by the cap. A delivery that is both a duplicate and over the cap counts as a duplicate.

The cap is one option for every rule, read by the node that holds the lease.

### Digests

When a rule cooldown ends and the cap suppressed deliveries in it, the lease holder creates one digest delivery for the rule at its next check, sent through the rule's channel like any delivery:

`Bellhop alert digest: notification rule dead-letters (deadLettered) suppressed 40 deliveries over its cap during its cooldown, for 40 subjects: …`

- It lists the subjects in the order they were first suppressed, up to 3000 characters, then says how many more there were. The store keeps the first 100.
- A digest never uses the rule's template, and is never suppressed or counted.
- Each digest is logged as `NotificationDigestCreated` (1076).

A flood therefore gives at most the cap's worth of alerts and one digest per cooldown, never silence.

### Deliveries that are retried or fail

While a delivery created in a cooldown is still pending, retries included, that cooldown stays open past its length, so a delivery still being retried is not joined by the next one. With the default retries, a cooldown can last about 20 minutes.

A delivery that fails after its last attempt closes its subject's cooldown at once, so a channel outage does not silence the subject. It still counts towards the cap.

### Conditions that last

A rule watching a condition records nothing for a subject while its subject cooldown is open, or once the cap has suppressed that subject in the open rule cooldown. So a condition that lasts is alerted once per cooldown, not suppressed every check. Once a delivery for it fails, the next check alerts it again.

<details markdown="1">
<summary>Tests that prove this</summary>

Proved by `NotificationCooldownStoreTests.EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCap`, `NotificationCooldownStoreTests.ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThem`, `NotificationCooldownStoreTests.APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEnd`, `NotificationCooldownStoreTests.ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotReset`, `NotificationCooldownPropertyTests.RandomFiringsOutcomesTestsDigestsAndClockMoves_MatchTheReferenceModel_AndKeepTheCooldownInvariants`, `DeadLetterCooldownTests.ASyncCrmJobDeadLetteredTwice2MinutesApart_UnderA10MinuteCooldown_IsSentOnce_AndSuppressedOnce`, `DeadLetterCooldownTests.MoreDeadLettersThanTheCapWithinOneCooldown_SendTheCapsWorth_AndOneDigestNamingTheRest_WhileTestDeliveriesAreSentAndNotCounted` and `DeadLetterNotificationTests.AJobDeadLetteredOnACombinedNodeThatHoldsTheLease_FiresTheRuleOnce_WithTheJobsIdAsSubject_WhicheverWayItWasDeadLettered`.

</details>

## What each trigger watches

The holder evaluates every rule at each check, in the store, across every namespace: one lease holder alerts for every application that shares the store.

Some triggers watch events, each of which happens once. Others watch conditions, read again at every check.

| Trigger | Watches | Subject |
|---|---|---|
| `DeadLettered` | events | the job's id |
| `RepeatedFailures` | events | the job's id |
| `RecurringLate` | events and a condition | the recurring job's name |
| `NodeLost` | events | the node's id |
| `FailureRate` | a condition | the job name |
| `QueueDepth` | a condition | the queue |
| `ThrottleStarved` | a condition | the throttle key |

Up to 100 events or subjects of a rule fire per evaluation. A rule with more is evaluated again, up to 10 times a check; the rest wait for the next check.

A rule whose evaluation fails is logged as `NotificationRuleEvaluationFailed` (1079, Warning) and the other rules are evaluated. While it keeps failing it is logged at Debug as `NotificationRuleEvaluationStillFailing` (1081) and at Warning again once a minute, and as `NotificationRuleEvaluationRecovered` (1082) once it is evaluated again.

### `DeadLettered`

Fires every time a job is dead-lettered, on any node, for any reason. A job requeued and dead-lettered again is alerted again.

<details markdown="1">
<summary>Upgrading: events 1077 and 2056 no longer exist</summary>

Earlier releases fired `DeadLettered` rules only for the jobs the lease holder itself dead-lettered, from a queue in its memory. That queue, and its events `NotificationDeadLettersDropped` (1077) and `NotificationDeadLetterNotQueued` (2056), are gone: every node's dead-letters are alerted, and the alerts registration need not run on a worker node.

</details>

### `RepeatedFailures`

Fires for every attempt that fails when the job's attempt number is the threshold.

- A failed attempt is an exception, a timeout, a permanent failure or a declined retry, the last attempt included.
- A lease expiry, a release at shutdown and a cancellation are not failed attempts.
- A requeue starts the count again.

### `RecurringLate`

Fires for a recurring job in three cases, two of them events and one a condition:

- **Missed** (event): every record of missed instants a recurring job's trigger, schedule change, pause or removal writes, one per record however many instants it covers.
- **Started late** (event): every occurrence whose job is created more than the tolerance after its due time.
- **Not started** (condition): a recurring job that is not paused or orphaned whose next run is due more than the tolerance ago, or with a waiting occurrence due that long ago.

So one occurrence can give up to three deliveries, not started, started late and missed, all for the same subject, and the subject cooldown merges those close together.

### `NodeLost`

Fires for every worker node whose latest heartbeat is `NodeLostAfter` old, as the holder's option sets it, once per heartbeat it went silent after.

- A node that heartbeats again and is lost again is alerted again.
- Only worker nodes send heartbeats, so only they can be reported.
- A worker that stops cleanly records it, waiting at most 5 seconds, and is not reported. One that cannot is logged as `NodeStopNotRecorded` (1080, Warning) and is reported once `NodeLostAfter` has passed.

### `FailureRate`

Fires for a job name, in every namespace, whose failed attempts are more than the threshold, a fraction, of its ended attempts (succeeded or failed) within the window. There is no minimum: one failed attempt out of one is a rate of 1.

<details markdown="1">
<summary>How each store counts the attempts, and when the counts lag</summary>

On PostgreSQL the attempts are counted from the store's first check of a failure-rate rule on, in whole minutes. So:

- a window's start may be up to a minute late;
- an attempt whose write commits after a later one was counted is not counted;
- the attempts of a job that retention or a delete removed still count until they leave the window.

The in-memory store counts from the jobs it holds, so a removed job's attempts no longer count there.

Each evaluation of a failure-rate rule counts at most 30,000 job transitions (every change of a job's state, not only ended attempts). With one such rule and the default `LeaseDuration` of 60 seconds, a check every 20 seconds, the counts keep up with about 1,500 transitions a second. Above that they lag, which is logged once as `NotificationRatesBehind` (4004, Warning), and `NotificationRatesCaughtUp` (4005) once they have caught up.

</details>

### `QueueDepth`

Fires for a queue with more Enqueued jobs than the threshold, counted over every namespace, as the queue-depth gauge counts them: a paused queue and jobs a queue limit holds back count.

### `ThrottleStarved`

Fires for a throttle key at its limit while a job it holds back, in a queue that is not paused, has waited Enqueued longer than the tolerance since it last entered Enqueued.

- A concurrency key is at its limit with as many processing jobs as its Max.
- A rate-limit key is at its limit with as many starts in its window as its limit.
- Nothing is starved while the maintenance pause is on.

### How an event is alerted once

The store finds the events from what it records. It marks each one delivered for the rule's name in the same lease-checked write that creates its delivery, also when that delivery is suppressed. So:

- whichever node holds the lease, and through every handover, an event is alerted once per rule name;
- events that happen while no node holds the lease are alerted when one next does.

An event whose job retention or a delete removed before a check found it is not alerted.

### New, edited and removed rules

A rule is known by its name, trigger, threshold and tolerance. The first evaluation of a rule the store has never seen with those starts it at the store's present, alerts nothing, and logs `NotificationRuleStarted` (1078, Information). Events recorded before a rule's start are never alerted by it.

- A new rule, a renamed one, or one whose trigger, threshold or tolerance changed does not alert the stored backlog. An event recorded between an edited rule's last check and its new version's first is alerted by neither.
- Changing a rule's channel, template, window or cooldown keeps it.
- A rule removed and added back unchanged, or an edit rolled back, continues where it stopped and alerts what happened meanwhile, but not what another version of the same name already alerted.

Neither store ever removes a rule's versions or the marks of the events it delivered: each threshold or tolerance edit adds a version, and each alerted event adds one mark per rule name, kept for good.

### Open transactions on PostgreSQL

On PostgreSQL an event is read only once every transaction that began before it has ended, since ids are given at insert and transactions commit out of order. A write transaction left open anywhere on the database server therefore holds back the events after it until it ends: they are delayed, never lost.

## Moving the database to another cluster

On PostgreSQL each event, and each rule's place among them, is positioned by the server's transaction ids, which belong to that server. A dump restored into another cluster, or a logical replica promoted in its place, has its own, usually lower.

Each rule whose place is then ahead of every transaction on the new server is logged once per node as `NotificationEventPositionsAhead` (4003, Error). It alerts none of its once-only events until the new server's transactions pass that place, which may take very long. Nothing is alerted twice meanwhile.

To start every rule afresh on the new server, stop the alerts nodes and run the statements below in the Bellhop schema (`bellhop` here). Before you do:

- Events recorded before the statements run that were not yet alerted are then never alerted, as for a new rule.
- The statements rewrite every row of the three tables, so run them when the load is low.

```
BEGIN;
UPDATE bellhop.job_transitions SET xact = NULL WHERE xact IS NOT NULL;
UPDATE bellhop.jobs SET xact = NULL WHERE xact IS NOT NULL;
UPDATE bellhop.recurring_misses SET xact = NULL WHERE xact IS NOT NULL;
UPDATE bellhop.notification_rule_versions
SET events_xact = txid_snapshot_xmin(txid_current_snapshot()), events_id = 0,
    starts_xact = txid_snapshot_xmin(txid_current_snapshot()), starts_id = 0;
COMMIT;
```

## Channels

A channel has a `Type` and, for the three webhook types, a `Url` and an optional `ClientName`:

| Type | What it sends | Accepted when |
|---|---|---|
| `Webhook` | a POST of a fixed JSON envelope (below) | the answer is any 2xx |
| `Slack` | a POST to a Slack incoming webhook: the message as plain text, with formatting, mentions and unfurling off | the answer is any 2xx |
| `Teams` | a POST to a Microsoft Teams Workflows webhook (the "post to a channel when a webhook request is received" flow): an Adaptive Card 1.4 with the message as plain text. The Office 365 connector webhooks that Microsoft is retiring are not supported | the answer is any 2xx |
| `Logger` | one log entry at `Critical`, category `Bellhop.Notifications`, event 1065 `NotificationAlert`: `Bellhop alert {DeliveryId} from notification rule {Rule} for {Subject}: {Message}` | always, unless the logger throws |

- `Url` is required for `Webhook`, `Slack` and `Teams`: an absolute `http` or `https` URL of at most 2048 characters, without user information. `Logger` takes neither `Url` nor `ClientName`.
- `ClientName` names the HttpClient registration the webhook is posted through. It is `Bellhop` by default, which `AddAlerts` registers as `AddHttpJobs` does, one registration for both. Another registration must be opted in with `UseForBellhopHttpJobs()`, the same opt-in as HTTP jobs'. A webhook that needs credentials gets them there, in a delegating handler or its default request headers, never in the URL.
- Channel names ignore case. A channel defined both in code (`AddChannel`) and in configuration is the code's, as a whole. Defining the same name twice in code throws.
- Channels are read once, at start: a change to the section applies at the next restart. A channel that is not valid, or whose `ClientName` is not opted in, fails the start before the store is touched. The error names each bad channel, and never its URL.
- A rule may name a channel that is not defined: that is not a start error. Its deliveries are not accepted on the node that sends them, so they are retried and then failed, with a reason that names the missing channel.

### Outbound rules

A webhook is an outbound call like an HTTP job's request, under the same rules:

- Its host must be on `Bellhop:DestinationAllowlist`, which is empty by default, so add `hooks.slack.com`, your Teams workflow's host or your receiver's host.
- A host only a wildcard entry covers must not resolve to a private or loopback address, which is checked again when the connection is made.
- A registration opted in with `UseForBellhopHttpJobs(hosts)` sends only to its hosts.
- A redirect is followed only to the same scheme, host and port, at most `MaxRedirects` times (0 by default).

A destination these rules refuse fails the delivery at once, as retrying cannot succeed: it is logged as `NotificationDeliveryFailed` and counted in the metric.

### Secrets

A webhook URL lets anyone who holds it post, so Bellhop treats it as a secret: logs, the stored reason of a failed attempt, exception messages, the dashboard and the channel's `ToString` name at most its host. A channel's name and type are not secret.

Keep the URL out of `appsettings.json` and source control, in a secret store or an environment variable such as `Bellhop__Notifications__Channels__ops-mail__Url`.

Request logging and tracing can still write the URL's path:

- **Request logging.** Microsoft.Extensions.Http's own request logging writes each URL with its path, so `UseForBellhopHttpJobs()` removes it from every registration it opts in, the `Bellhop` one included. A logger you add after it logs the path again.
- **Tracing** is not covered. The HttpClient instrumentation of OpenTelemetry or Application Insights records each request's URL with its path (`url.full`, the query redacted), so filter Bellhop's webhook requests out of it, or keep traces as private as the URLs.

## Message templates

A rule's `Template` is the message its notifications carry. Without one, the message is `Bellhop alert: notification rule {rule} ({trigger}) fired for {subject}.` The placeholders are:

| Placeholder | Value |
|---|---|
| `{rule}` | the rule's name |
| `{trigger}` | the trigger's camelCase name, such as `queueDepth` |
| `{subject}` | what the delivery is about: a job, a job name, a queue, a node or a throttle key |
| `{deliveryId}` | the delivery's id |
| `{createdAt}` | when the delivery was created, in UTC, as `yyyy-MM-ddTHH:mm:ssZ` |

Anything else, an unknown placeholder such as `{job}` included, is literal text, so a template keeps rendering as it did when later versions add placeholders. There is no escape syntax.

Test deliveries and digests differ:

- A test delivery's message is `Bellhop test alert for notification rule {rule} ({trigger}), sent with 'send test' on the dashboard.`, or, when the rule has a template, the template after `[Test] `.
- A digest has a message of its own (see [Cooldowns, the cap and digests](#cooldowns-the-cap-and-digests)), its subject is `digest`, and its subjects are placed as values.

### Escaping

The template's own text is kept as written. Every value a placeholder puts in is treated as untrusted, as a subject may come from a job's or a queue's name. Each control, format (bidirectional overrides, zero-width characters) and line or paragraph separator character in it is written as `\uXXXX`. Then, per channel:

- `Webhook`: the body is written by a JSON writer, so no value can break out of its string, and is sent as `application/json; charset=utf-8`.
- `Slack`: the whole text escapes `&`, `<` and `>` as Slack requires, so no `<!channel>`, user mention or `<url|label>` link can be formed, and the request turns parsing, link names and unfurling off. Values are also defanged: a zero-width space follows every `.`, `:` and `@` in them, so a value cannot become a link, a domain, an e-mail address or a plain `@channel`.
- `Teams`: the text goes in a TextRun, which reads no Markdown; values are defanged as for Slack.
- `Logger`: the rule, the subject and the message are logged as structured values, neutralized as above.

Beside the message, a `Webhook` body carries the delivery's fields, the rule and the subject as stored:

```json
{"deliveryId":42,"rule":"backlog","trigger":"queueDepth","subject":"default","isTest":false,"isDigest":false,"createdAt":"2026-11-21T10:15:00Z","attempt":1,"message":"Bellhop alert: notification rule backlog (queueDepth) fired for default."}
```

## Sending, retries and failures

The node that holds the notification lease sends the due deliveries, on a loop apart from the lease's, so a slow channel never delays a renewal or the node's stop.

- Every 5 seconds it reads up to 20 due deliveries and sends them, at most 4 at once, each on its own.
- Before each attempt it records the attempt in the store, so a node that crashes after sending still counts it.
- A webhook has 10 seconds to answer, over the whole exchange.
- Every write is checked against the lease in the same store step, so a node that lost the lease changes nothing.

### Outcomes of an attempt

- **Accepted**: the delivery is `Sent` and never attempted again; logged as `NotificationDeliverySent` (1066).
- **Not accepted**: an answer other than 2xx, a redirect not followed, a refused connection, a host that does not resolve, no answer within 10 seconds, or no rule or channel of that name on the sending node. While attempts remain, the delivery stays `Pending` and is attempted again; logged as `NotificationDeliveryRetrying` (1067), with the reason and the wait.
- **Failed**: after the last attempt, or at once when the outbound rules refuse the destination, the delivery is `Failed`, logged as `NotificationDeliveryFailed` (1068, Error) with the rule, the channel, its type and host and the reason, and counted in the metric. The dashboard's Notifications page lists failed deliveries with their reason.

### The retry schedule

A delivery that is not accepted is attempted again after 10 seconds, 2 minutes, 8 minutes and then every 10 minutes, so the default 5 attempts span about 20 minutes.

`Bellhop:NotificationMaxAttempts` sets the attempts in all, the first included, for every delivery the node sends: 5 by default, and from 1 to 20. A smaller value cuts the schedule, a larger one adds attempts 10 minutes apart.

Attempts are counted in the store, so a delivery started by one lease holder continues on the next with the attempts already made.

### At-least-once sending

A delivery is sent at least once. A receiver that must not act twice dedupes by the delivery id.

When the outcome of a send cannot be recorded, because the lease was lost meanwhile (`NotificationOutcomeUnrecorded`, 1069) or the node stopped mid-send, the delivery keeps its recorded attempt, and the lease holder sends it again once its wait has passed. When that attempt was the last, the delivery is failed with a reason saying its outcome is unknown.

<details markdown="1">
<summary>What is logged when the sending loop itself fails</summary>

| Failure | Logged as |
|---|---|
| A failed read of the due deliveries | `NotificationSendingFailed` (1070), then at Debug while it lasts, and `NotificationSendingRecovered` (1072) when it ends |
| A failed write of one delivery | `NotificationDeliveryWriteFailed` (1073), once per delivery and poll while the store refuses writes |
| An unexpected failure while sending, which leaves the deliveries as the store recorded them | `NotificationSendingError` (1074, Error) |

</details>

### The failed-deliveries metric

The counter `bellhop.notifications.failed` (unit `{delivery}`; `bellhop_notifications_failed_total` in Prometheus) counts the deliveries the node marked failed. It is tagged with `bellhop.notification.rule` and `bellhop.notification.channel`, the names of the rule and the channel. Alert on it to learn that alerts are not getting through.

### Send test

'Send test' on the Notifications page creates a test delivery for a rule, which the lease holder sends through the rule's channel like any delivery, outside the rule's cooldowns.

- A test requested while no node holds the lease stays pending until one does, however long that takes.
- Pressing it again while the rule's test is pending, retries included, returns that test rather than creating another, so a test that is waiting out its backoff is not sent sooner.
