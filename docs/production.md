# Running in production

## Health checks

Bellhop adds a health check that reports the node Healthy, Degraded or Unhealthy:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/HealthEndpoints.cs#health-registration -->
```csharp
builder.Services.AddHealthChecks().AddBellhopHealthCheck(tags: ["ready"]);
```

**Map it to readiness, not liveness.** A database outage must not take your application down: while the store cannot be reached the node keeps retrying, the host keeps running, and the check reports Unhealthy. An orchestrator that restarts on a failed liveness probe would restart the pod in a loop for as long as the outage lasts; one that takes the pod out of readiness simply waits:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/HealthEndpoints.cs#health-endpoints -->
```csharp
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
// Liveness runs no check, so a store outage never restarts the pod.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
```

The check reports Unhealthy while the node is still starting, while the store does not answer or its schema is not one this version runs on, and on a worker node while its loops have stopped or keep failing. It reports Degraded while jobs wait longer than `SchedulingLagThreshold` (60 seconds) to be claimed, or failures and dead letters on this node pass their thresholds. After an Unhealthy run, the first passing run reports Degraded, and the node reports Healthy again only after `HealthyAfterPasses` (3) passing runs in a row. ASP.NET Core's health endpoints answer Degraded with 200, so readiness fails only while the node is Unhealthy.

The check's description names only exception types, but the result carries the exception: keep the default response writer on probes that anyone can reach, since a writer that serializes the entries would publish exception messages. Each readiness probe reads the store, so restrict the probes to your orchestrator where you can (for example with `RequireHost` on a management port).

**`MinNodesAlive` fails every worker node at the same moment.** With `Bellhop:MinNodesAlive` above its default of 1, each worker node reports Unhealthy while fewer worker nodes than that have sent a heartbeat within `NodeLostAfter` (5 minutes). They all see the same count, so they all fail together: an orchestrator that restarts on Unhealthy restarts the whole cluster at once. Use it for alerting or readiness, never for liveness. Nodes that only enqueue (`AddClient`) never evaluate it, so a lost worker never takes a web API out of readiness.

## The dashboard's access rules

The dashboard is protected by your application's ASP.NET Core authorization; there is no Bellhop authorization filter to write.

- **With an authorization requirement**, such as `.RequireAuthorization("Admins")`, the users it accepts can view every page and operate: trigger, pause and edit recurring jobs, requeue dead letters, and pause and resume queues. Once permission policies, roles or claims (below) decide the levels, the requirement still has to pass but grants no level of its own.
- **With separate view and operate policies**, viewers see everything and only operators change anything:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-policies -->
```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("JobsViewers", policy => policy.RequireRole("Support", "Admins"));
    options.AddPolicy("JobsOperators", policy => policy.RequireRole("Admins"));
});
```

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-permission-policies -->
```csharp
app.MapBellhopDashboard("/jobs").RequirePermissionPolicies("JobsViewers", "JobsOperators");
```

- **By role or claim**, without writing policies: each `.RequireRole(...)` grants its level to signed-in users in any of its roles, and each `.RequireClaim(...)`, such as `.RequireClaim(DashboardPermission.Operate, "scope", "jobs.operate")`, to signed-in users with that claim (`.RequireClaim(DashboardPermission.View, "scope")`, with no values, accepts any value). The calls add up: a user needs any one of them, not all, and gets the highest level among those they hold, operate including view. A rule that needs a role and a claim together is a policy for `.RequirePermissionPolicies(...)`. Here Support views and Admins operate:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-roles -->
```csharp
app.MapBellhopDashboard("/jobs")
    .RequireRole(DashboardPermission.View, "Support")
    .RequireRole(DashboardPermission.Operate, "Admins");
```

- **Roles and claims match as on your other endpoints**: values case-sensitively, claim types in any case, as ASP.NET Core's own `RequireRole` and `RequireClaim` do.
- **A signed-in user with none of them** is refused with 403, or views where `.AllowAnonymous()` lets anonymous requests view; an anonymous request gets your scheme's challenge.
- **Next to `.RequireAuthorization(...)`**, every request must still pass that policy. So `.RequireAuthorization("Admins").RequireRole(DashboardPermission.View, "Support")` lets only Admins who are also in Support view, and nobody operate; the node warns about it when it starts (event 3016) unless the dashboard is `.ReadOnly()`. Next to `.RequirePermissionPolicies(...)`, each policy, role and claim grants its own level.
- **`.ReadOnly()`** refuses every operate action, whoever asks.
- **Outside Development the application does not start** with a dashboard that has no authorization requirement, unless you call `.AllowAnonymous()`, which lets anonymous requests view it but never operate. A dashboard protected only by the host's fallback policy can be viewed, never operated.
- **In Development**, a dashboard with no requirement is open: anonymous requests can operate when the request's host name is a loopback name (`localhost` or a name under it, or a loopback address such as `127.0.0.1` or `[::1]`), and only view otherwise; with a fallback policy it is view-only for requests that pass it. The host-name rule protects browsers against DNS rebinding; it does not stop another machine, which can send any host name. So keep a Development application bound to loopback, or give its dashboard a requirement, and never run a reachable deployment in the Development environment. The node logs which rules it applies when it starts.

View shows every job's arguments, parameters and failure stack traces. Allow anonymous viewers only where everyone who can reach the dashboard may see that, and keep secrets and personal data out of job arguments: pass ids, as `SendWelcomeEmail(UserId)` does.

Every page holds a Server-Sent Events stream open for live updates, one connection per open tab. Browsers allow only six connections to one origin over HTTP/1.1, so serve the dashboard over HTTP/2 (Kestrel and most proxies do over HTTPS) if operators keep many tabs open.

## PostgreSQL

- Bellhop keeps its tables in a schema of its own, `bellhop` by default (`UsePostgres(connectionString, options => options.Schema = "jobs")` changes it), and nothing outside it.
- While `Bellhop:AutoMigrate` is on, its default, the first node to start creates or upgrades the schema, under a lock so that nodes starting together migrate it once. To have a DBA apply changes instead, turn it off and give them the script from `BellhopSchema.GetScript(BellhopSchema.Postgres, fromVersion)`.
- With `Bellhop:AutoMigrate` off, the nodes' role needs no more than `USAGE` on the schema, `SELECT`, `INSERT`, `UPDATE` and `DELETE` on its tables, and `USAGE` on its sequences, which give jobs their ids, enqueue order and lease tokens. Migrating needs the right to create objects in the schema as well.
- The connection string comes from configuration, never from code: user secrets while you develop, your host's secret store or environment variables in production. Bellhop never logs it.
- Bellhop's SQL uses nothing newer than PostgreSQL 12. The test suite runs against PostgreSQL 18 by default.
- Leave the database's `default_transaction_isolation` at `read committed`, PostgreSQL's default. A continuation is resolved by a second statement in its parent's write, which must see a continuation added while that write waited; under `repeatable read` it would not, and the continuation would keep awaiting. A batch is moved the same way, by a statement that must see the other members that finished while its member's write waited for the batch.
- Upgrade every node before using continuations or chains (`ContinueWithAsync`, `ChainAsync`). A node of the release before keeps working on the new schema, but when it finishes or cancels a job it does not resolve that job's continuations, which then keep awaiting until an operator cancels them.
- Apply the schema's job results (version 8) before any node of this release runs jobs, with `Bellhop:AutoMigrate` on or by your DBA's script. On version 7 such a node's requeues fail, and so does every success of a job that returns a result. A node of the release before keeps working on version 8, but a job it requeues keeps its earlier result, which `GetResultAsync` then returns again once the job succeeds on that node, since that node stores no new one.
- Upgrade every node before creating batches (`CreateBatchAsync`). A node of the release before keeps working on the new schema, but it never moves a batch: when it finishes, cancels or deletes a member, the batch stays open and its batch continuations keep awaiting, even once every member has finished, until an operator cancels them. It also deletes or removes a job without cancelling the job's awaiting continuations.
- With `Bellhop:AutoMigrate` off, apply the batches migration (schema version 9) before you start a node of this release, which refuses to start on version 8. On version 9, one version back as a rolling deploy allows, the node runs, but deleting a job and removing jobs by retention scan the whole `job_index` table until version 10's index of it by job id is applied.
- Building that index (version 10) blocks writes to `job_index` while it runs, so enqueues of jobs with tags or a correlation id, deletes and retention wait. On a large table apply it when the load is low.

## Alerts

Notification rules are evaluated on nodes with the alerts registration, `AddAlerts`. It is separate from the client and the worker, so it can sit on a web node, on a worker node or on a node of its own, and a node-lost alert still fires when the last worker is down. A node without it reads no rule and evaluates none. A web node that enqueues jobs and alerts:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/Alerts.cs#alerts-registration -->
```csharp
bellhop.AddClient().AddAlerts(alerts => alerts.AddRule(new NotificationRule
{
    Name = "backlog",
    Trigger = NotificationTrigger.QueueDepth,
    Threshold = 500,
    Channel = "ops-pager",
    Cooldown = TimeSpan.FromMinutes(30),
}));
```

Rules can also be defined in configuration section `Bellhop:Notifications:Rules`, one entry per rule, named by its key:

```json
{
  "Bellhop": {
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
      }
    }
  }
}
```

- `Trigger` and `Channel` are required. `Template` and `Cooldown`, 10 minutes by default, are optional. Durations are written as `[d.]hh:mm:ss`, such as `00:30:00`.
- Each trigger reads its own settings, and a rule sets exactly those: `Threshold` for `RepeatedFailures` (the attempt number), `FailureRate` (a fraction below 1, with its `Window`) and `QueueDepth`; `Tolerance` for `RecurringLate` and `ThrottleStarved`; nothing more for `DeadLettered` and `NodeLost`. A setting the trigger does not read, or one Bellhop does not read at all, is an error.
- Rule names ignore case. A rule defined both in code and in configuration is the code's, as a whole: in the example, `backlog` notifies `ops-pager` above 500, not `ops-mail` above 100.
- Rules are not secret: every dashboard viewer sees their settings, templates included. Keep credentials out of them.
- The section is read through `IOptionsMonitor`, so a reload applies at the next check. A reload with an invalid rule is not applied at all and is logged as `NotificationRulesRefused` (event 1043); at start, an invalid rule fails the start.

Among the running nodes with the alerts registration and at least one rule, one holds the store's notification lease, for `LeaseDuration` and renewed every `LeaseDuration / 3`, and only that node evaluates the rules and writes their deliveries. The store checks the lease in the same write as each delivery, so a node that paused past its lease and resumes writes nothing. A stopping node releases the lease and another takes it at its next check; a crashed one's lease is taken once it has expired. The holder publishes its rules to the store, and the dashboard's Notifications page lists them, with the node that holds the lease, or a warning when none does: then no rule is evaluated anywhere.

On PostgreSQL the notification tables come with schema version 5. A node that runs on version 4, with `Bellhop:AutoMigrate` off during a rolling deploy, starts, but its notification checks fail and log `NotificationCheckFailed` (event 1038) until the migration is applied; then it takes the lease without a restart.

Proved by `NotificationDutyTests.OfSeveralAlertsNodes_OneTakesTheLease_AndRenewsItEveryHeartbeatInterval_WhileNoOtherTakesIt`, `NotificationDutyTests.AHolderThatPausesPastTheLease_LosesItToAnotherNode_OnlyOnceLeaseDurationHasPassedSinceItsLastRenewal_AndItsPreparedWriteFails`, `NotificationDutyTests.ANodeWithoutTheAlertsRegistration_RunsNoNotificationCheck_WithOrWithoutTheWorker_WhileAnAlertsNodeBesideItDoes`, `NotificationLeaseStoreTests.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease` and `AlertsTests.TheSnippetAndTheConfigurationOnThePage_LoadBothRules_TheCodesBacklogReplacingTheConfigurations`.
