# Concepts

This page says what Bellhop guarantees and what it leaves to your handlers. Read it after [getting started](getting-started.md), before you rely on when and how often a job runs.

The sections come in six groups:

- **Delivery:** [at-least-once delivery](#at-least-once-delivery), [leases and the duplicate window](#leases-and-the-duplicate-window), [retries](#retries) and [timeouts](#timeouts).
- **Creating jobs:** [unique keys](#unique-keys), [bulk enqueue, results and waiting](#bulk-enqueue-results-and-waiting), [enqueueing inside the application's transaction](#enqueueing-inside-the-applications-transaction), and [tags and correlation ids](#tags-and-correlation-ids).
- **Composing jobs:** [continuations and chains](#continuations-and-chains) and [batches](#batches).
- **Limiting and observing runs:** [throttles](#throttles) and [captured logs and progress](#captured-logs-and-progress).
- **Recurring jobs:** [misfire](#misfire), [overlap](#overlap), [time zones](#time-zones), [validity windows](#validity-windows) and [recurring jobs in configuration](#recurring-jobs-in-configuration).
- **Sharing a store:** [namespaces](#namespaces).

Two features have pages of their own: [HTTP jobs](http-jobs.md) and [masking sensitive values](masking.md).

## At-least-once delivery

Bellhop runs every job at least once, and sometimes more than once. A job's handler can start again when:

- the node running it crashed or lost the store, and another worker recovers the job once its lease has expired (see [leases and the duplicate window](#leases-and-the-duplicate-window));
- the handler threw, or ran past its timeout, and the job is retried;
- the host shut down while the handler was still running after `ShutdownTimeout` (30 seconds), and the job was handed back for another node to run.

So **write handlers that are idempotent**: running one twice for the same job must do no more harm than running it once. Give side effects a key derived from the job, and let the system you call refuse the second attempt:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/ChargeOrder.cs#idempotent-handler -->
```csharp
[JobName("charge-order")]
public sealed record ChargeOrder(Guid OrderId) : IJob;

public sealed class ChargeOrderHandler(IPayments payments) : IJobHandler<ChargeOrder>
{
    public Task HandleAsync(ChargeOrder job, JobContext ctx, CancellationToken ct)
    {
        // The idempotency key makes a second run of the same job charge nothing twice.
        return payments.ChargeOnceAsync(job.OrderId, idempotencyKey: $"charge-order:{job.OrderId}", ct);
    }
}
```

A node that has lost a job's lease does not stop its handler, and the handler's token is not signalled. The store refuses whatever that run then reports and discards it (event 2034, `JobCompletionRefused`), so the job's outcome is the other run's. Its side effects still happen, and an idempotent handler is the only defence against them.

## Leases and the duplicate window

A worker that claims a job holds a lease on it for `LeaseDuration`, **60 seconds** by default. It renews the lease every third of that, every 20 seconds, for as long as the handler runs. So a long job never loses its lease while its node is alive and reaches the store.

A node stops renewing when it has crashed or cannot reach the store. Any worker node then recovers the job once the lease has expired by the store's clock, within one `PollInterval` (1 second) after that. The job goes back to enqueued at once, with no retry wait, and the interrupted run counts as one of its attempts. At its last attempt it is dead-lettered instead, as [retries](#retries) describes.

**The duplicate window is the lease length**, 60 seconds by default. A job whose node is lost can start again on another node as soon as its lease has run out, so two runs of one job can begin up to `LeaseDuration` apart. A shorter lease recovers crashed jobs sooner but renews more often. Set it with `Bellhop:LeaseDuration` (from 1 second to 1 day).

## Retries

A job has 5 attempts by default, the first included. After a handler throws, the job waits 10 seconds, 1 minute, 5 minutes and 30 minutes before its next attempts, each wait varied by up to 20%. After its last attempt it is dead-lettered: it runs no more unless it is requeued. Throw `PermanentJobFailureException` to dead-letter it at once.

Failures, timeouts and recovered runs all use up the same attempts. Set `MaxAttempts` and `RetryDelays` per call, with `ConfigureJob`, with `[Retry]` or globally.

## Timeouts

> **Every job has a timeout of 5 minutes unless you give it another.** A job that ran for an hour under another library times out here after 5 minutes and is retried. Give long jobs their own timeout.

When the timeout passes, the handler's cancellation token is signalled. A handler that honours it fails the attempt with reason Timeout, and the job is retried or dead-lettered like any failure.

A handler that ignores its token is abandoned after `TimeoutGracePeriod`, 30 seconds. The attempt fails the same way and its worker slot is freed, but the handler keeps running in the process, and whatever it does later is ignored. So pass `ct` on to everything a handler awaits.

Set a job type's timeout with an attribute, in seconds:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/RebuildSearchIndex.cs#timeout-attribute -->
```csharp
[JobName("rebuild-search-index")]
[Timeout(3600)]
public sealed record RebuildSearchIndex : IJob;
```

Set one job's timeout when you create it:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/Timeouts.cs#timeout-per-enqueue -->
```csharp
await jobs.EnqueueAsync(new RebuildSearchIndex(), new EnqueueOptions { Timeout = TimeSpan.FromHours(2) }, ct);
```

Set the timeout of every job that has none of its own:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/Timeouts.cs#timeout-default -->
```csharp
builder.Services.AddBellhop(bellhop => bellhop.Configure(options => options.DefaultJobTimeout = TimeSpan.FromMinutes(30)));
```

The call's timeout wins over `ConfigureJob`, which wins over the attribute, which wins over `DefaultJobTimeout`. The result is stored with the job when it is created.

## Unique keys

A unique key stops the same work from being created twice. A job holding a key is active while it is scheduled, enqueued, processing, awaiting, failed and waiting for its retry, or unroutable. While it is active, a call with that key creates nothing, whatever the job's name or queue:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/UniqueKeys.cs#unique-key -->
```csharp
var result = await jobs.EnqueueAsync(new ChargeOrder(orderId), new EnqueueOptions { UniqueKey = $"charge-order:{orderId}" }, ct);
// result.WasDuplicate is true when an active job already held the key; result.JobId is then that job's id.
```

The duplicate policy says what such a call does instead:

- `Ignore`, the default, returns the active job's id.
- `Error` throws `DuplicateJobException`.
- `ReplaceSchedule` moves a scheduled holder to the new time.

Set the policy per call, with `ConfigureJob`, or with `[Unique(Policy = ...)]`. The attribute sets only the policy: the key always comes with the call. The key is free again once its job has succeeded, been dead-lettered or been cancelled.

A unique key guards against a second *job*, not a second *run*: a retry or a recovered job is the same job, still holds its key, and runs again. Use unique keys and idempotent handlers together.

## Bulk enqueue, results and waiting

`EnqueueManyAsync` stores many jobs in one call, each with the settings its options give it:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/ShippingQuotes.cs#bulk-enqueue -->
```csharp
// One round-trip: every quote is stored, or none is.
var quotes = await jobs.EnqueueManyAsync(parcelsPerOrder.Select(parcels => new QuoteShipping(parcels)), ct: ct);
```

### All or none, in one round-trip

Every job is checked and serialized before the store is reached. One that `EnqueueAsync` would refuse, such as a payload over `PayloadHardLimit`, fails the whole call with nothing stored. The store then writes every job in one step: no reader or worker sees part of a call, and jobs of equal priority are claimed in the call's order.

A call that fails because the store failed or did not answer may have stored all of its jobs, never only some. A store may limit one call's size (PostgreSQL takes at most 1 GB of payloads in one statement), so split very large sets into several calls.

### Duplicates in a bulk call

- Under `Ignore`, a job whose unique key an active job holds is not created: its result is the holder's id with `WasDuplicate` set, and the rest of the call is stored. `ReplaceSchedule` does the same, because it has nothing to move when nothing is scheduled.
- Under `Error` the whole call is refused with `DuplicateJobException` and stores none of its jobs.
- Two jobs of one call may not have the same key.

Under [inline execution](testing.md#inline-execution), a testing mode that runs each job inside the enqueue call, the call runs every job it created, in its order.

### Results

A job declared as `IJob<TResult>` keeps what its handler returns. The result is serialized when the job succeeds and stored in the same write, so `GetResultAsync<T>` reads it on any node from the moment the job reads as succeeded.

A result larger than `ResultSizeLimit` is not stored. The limit is 1 MB (1,048,576 bytes of the result's UTF-8 JSON) by default. The job still succeeds and keeps only the mark that its result was dropped, and a warning (event 2201, `JobResultDroppedForSize`) gives the size and the limit.

A result is part of its job: it goes when the job is deleted or removed by retention, a requeue clears it, and the next success replaces it.

When there is no result to read, `GetResultAsync` says why with its exception:

| Exception | Why |
|---|---|
| `JobNotFoundException` | no job has the id |
| `JobNotFinishedException`, with the job's `State` | the job has not succeeded |
| `JobResultNotStoredException` | the job succeeded without a stored result; it carries the `Size` and the `Limit` when the result was dropped |

All three are `InvalidOperationException`s, so one catch takes them all. On a store that keeps no results the call throws `NotSupportedException`.

### Waiting

`WaitForCompletionAsync` returns the job once it has succeeded, been dead-lettered or been cancelled. When the timeout passes first, it returns the job as it reads then, so its `State` tells a finish from a timeout. Null means no job has the id. A failed attempt that will be retried does not end the wait. A job that finishes on the waiting node ends it at once; one that finishes on another node is seen within one `PollInterval`:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/ShippingQuotes.cs#wait-and-read -->
```csharp
// Returns as soon as the quote has finished, on this node or another, or once a minute has passed.
var job = await jobs.WaitForCompletionAsync(quote.JobId, TimeSpan.FromMinutes(1), ct);
decimal? price = job?.State == JobState.Succeeded ? await jobs.GetResultAsync<decimal>(quote.JobId, ct) : null;
```

## Enqueueing inside the application's transaction

A job can be created inside the application's own database transaction, so it exists exactly when the data saved with it does.

- On the PostgreSQL, SQL Server and SQLite stores, pass the open transaction as `EnqueueOptions.Transaction` to `EnqueueAsync` or `ScheduleAsync`. [SQLite](sql-stores.md#creating-a-job-in-your-own-sqlite-transaction) and [SQL Server](sql-stores.md#creating-a-job-in-your-own-sql-server-transaction) each have notes of their own.
- With the Bellhop.EntityFrameworkCore package, `dbContext.EnqueueAsync(job)` uses the context's current transaction.

The job and its history are written in that transaction: no worker sees or claims the job until it commits, and a rollback leaves nothing. Bellhop never commits, rolls back or disposes the transaction.

The transaction must be on the store's own database. These are refused:

- A transaction of another provider, one that has completed, or one on another database, with `ArgumentException`. Nothing is written and the transaction stays usable.
- Any transaction on a store without transactional enqueue, such as the in-memory store, with `NotSupportedException`.
- A context with no current transaction, which includes a context enlisted in a `TransactionScope`. Bellhop refuses it instead of enqueueing outside the transaction.
- A transaction passed to `ContinueWithAsync`, `ChainAsync` or, under inline execution, an enqueue.

Writing in your transaction has consequences:

- Bellhop cannot see the commit, so a job created this way raises no `OnEnqueued` and is not counted in `bellhop.jobs.enqueued`. It is logged at Debug instead, with event 2220.
- Any database error inside the transaction aborts it, as PostgreSQL does, and the application rolls it back.
- The application's database role needs USAGE on the Bellhop schema, SELECT, INSERT and UPDATE on its `jobs` and `job_transitions` tables, and USAGE on its sequences. Without them the write fails and aborts the transaction.
- The job wakes workers with a NOTIFY sent on commit, so the transaction cannot be prepared for two-phase commit.
- A unique key's holder is not locked while the transaction is open. The exception is `ReplaceSchedule`: moving a scheduled holder's time holds that job's row until the transaction ends.

## Tags and correlation ids

A tag files a job so it can be found later: by the dashboard's tag filter, or by a bulk requeue of dead letters with that tag. A tag is one string, `key` or `key:value`, such as `billing` or `tenant:acme`. A query matches the exact string, so `tenant` does not find `tenant:acme`.

A job gets its tags from four places, all kept:

- `EnqueueOptions.Tags`;
- `[Tag("...")]` on the job type (once per tag);
- an `IEnqueueMiddleware` registered in dependency injection, which runs for every job created through `IJobClient` and can also set typed parameters such as a tenant id;
- the running handler, through `ctx.AddTagAsync`.

The rules for tags:

- A tag given twice is kept once, and a job carries at most 20.
- A malformed tag fails the call with `ArgumentException`, and nothing is stored. A tag is malformed when it is empty, has more than one `:`, has an empty key or value, has white space at either end or next to the `:`, or holds a control character.
- A job's tags are stored and indexed in the same write as the job, kept by a requeue, and removed with the job. A handler's tag is stored and indexed at once and kept whatever the attempt's outcome.
- Enqueue middleware does not run for jobs Bellhop creates itself, such as recurring occurrences, which carry their job type's `[Tag]` tags only. Continuations, chain steps and batch jobs get only their own tags, never their parent's.

### Correlation ids

A correlation id ties together the jobs of one flow. Some jobs inherit theirs:

- A job created during a job's execution, and every continuation and chain step, carries its parent's correlation id.
- A batch continuation carries that of the call that created the batch.
- Every job of one `EnqueueManyAsync`, `ChainAsync` or `CreateBatchAsync` call shares one.

Any other job captures one when it is created, from the first source that has one:

1. the application's `ICorrelationIdAccessor`;
2. the request header that `Bellhop:CorrelationIdHeader` names, read through the application's `IRequestHeaders` (an ASP.NET Core application adapts `IHttpContextAccessor` in a few lines);
3. the trace id of the caller's current `Activity`;
4. a new random id of the same shape.

A source whose value is too long, is padded or holds a control character is skipped with warning 2280, which never logs the value.

Nothing can change a job's correlation id after it is created, so a handler cannot rewrite it: it is a field of the job, not a parameter. The handler reads it as `ctx.CorrelationId`, and the dashboard's jobs list filters by it.

## Continuations and chains

A continuation is a job that waits for another job, its parent, to finish. `ContinueWithAsync` stores it awaiting, and no worker runs it until the parent's outcome releases it:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/Continuations.cs#continuation -->
```csharp
var charge = await jobs.EnqueueAsync(new ChargeOrder(orderId), ct: ct);
// Awaits the charge: enqueued once it has succeeded, cancelled if it is cancelled.
var receipt = await jobs.ContinueWithAsync(charge.JobId, new SendReceipt(orderId), ContinuationCondition.OnSuccess, ct: ct);
```

The condition says which outcome releases it:

| Condition | Released by |
|---|---|
| `OnSuccess` | the parent's success |
| `OnFailure` | the parent's dead-lettering |
| `OnCompletion` | either |

A failed attempt that will be retried does not count as an outcome, so a continuation waits through its parent's retries. When the outcome does not match the condition:

- An `OnFailure` continuation of a parent that succeeds is cancelled, with reason `ConditionNotMet`.
- An `OnSuccess` continuation of a dead-lettered parent keeps awaiting, since the parent can still be requeued and succeed.
- Cancelling a parent cancels every continuation below it, whatever the condition.

The continuation is decided in the same store write as the parent's outcome, so no one sees the parent finished while the continuation still awaits. One added to a parent that has already finished is decided at once.

Adding a continuation to a parent id that no stored job has throws `ParentJobNotFoundException` and stores nothing. No stored job has the id when the parent never existed, was deleted or was removed by retention. The exception is a `JobNotFoundException` whose `JobId` is the parent's.

`ChainAsync` stores a run of jobs in one step, so either the whole chain exists or none of it does. The first job is enqueued, and each later one is an `OnSuccess` continuation of the one before it. A dead-lettered step holds the rest of the chain until it is requeued and succeeds. A cancelled step cancels the rest.

A parent that is requeued and finishes again releases nothing a second time, and does not bring back the continuations cancelled with it: create those again.

## Batches

A batch is a named group of jobs that `CreateBatchAsync` stores in one step, together with its batch continuations. A batch continuation is a job that waits for the whole group instead of one job:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/Batches.cs#batch -->
```csharp
// Stored in one step: the quotes, and the charge that awaits all of them.
var batch = await jobs.CreateBatchAsync(
    $"quotes of order {orderId}",
    [.. parcelsPerShipment.Select(parcels => new BatchJob(new QuoteShipping(parcels)))],
    [new BatchContinuation(new ChargeOrder(orderId), ContinuationCondition.OnBatchSucceeded)],
    ct);
```

- Either the batch, every member and every continuation are stored, or none of them is, and no worker claims a member before the rest is stored.
- A batch is complete at creation: no job can be added to it later, and neither can a continuation.
- Its members are enqueued at once. Each member's `JobContext.BatchId` and `JobInfo.BatchId` name the batch, and so do those of the batch's continuations.
- `GetBatchAsync` reads the batch's state.
- A name is a label, not a key: two batches may share one.
- A batch with no jobs is refused with `ArgumentException`.

### Batch states

| State | The batch is in it |
|---|---|
| `Open` | until every member has finished |
| `Succeeded` | when every member has succeeded |
| `Completed` | when every member has succeeded, been dead-lettered, been cancelled or been deleted, and at least one did not succeed |

A deleted member counts as finished and not succeeded. A failed attempt that will be retried does not count as finished.

`Completed` is not final: when the members that did not succeed are requeued and succeed, the batch is upgraded to `Succeeded`. `Succeeded` is final: a member requeued and finishing again changes nothing.

The batch moves in the same store write as the member's outcome that decides it, so two members finishing at once on two nodes move it once.

### Batch continuations

- An `OnBatchSucceeded` continuation is enqueued when its batch succeeds, from open or by an upgrade. While the batch stays completed it keeps awaiting, since the batch can still succeed, and an operator can cancel it.
- An `OnBatchCompleted` continuation is enqueued when its batch completes or succeeds, whichever comes first.

Each is enqueued at most once, and one an operator cancelled stays cancelled. `ContinueWithAsync` does not take the batch conditions.

### Duplicates in a batch

When an active job holds the unique key of one of a batch's jobs:

- Under `Error` the whole call fails with `DuplicateJobException` and stores nothing.
- Under any other policy that job is not created and is not a member. Its result is the holder's id with `WasDuplicate` set, and the batch waits only for the members it created.

A batch none of whose members was created is stored succeeded, and its continuations are enqueued.

### Deleting and retention

Deleting a job, or removing it by retention, cancels every continuation still awaiting it, with reason `ParentRemoved`, and the ones below those with `ParentCancelled`.

Retention keeps every member of a batch that is open or completed, so the batch can still finish or be upgraded. A batch is removed once it is completed or succeeded and every member still stored is past its state's retention, measured from when it last finished. The batch and those members are removed in one step, and its awaiting continuations are cancelled with reason `BatchRemoved`. Requeuing a member postpones the removal; a deleted member does not hold it back.

Under inline execution the call that creates a batch runs its members, then the batch continuations the last of them releases.

On PostgreSQL, upgrade every node before creating batches, as [the PostgreSQL store](sql-stores.md#postgresql) explains.

## Throttles

Throttles hold a job back at claim time, on every node at once, without failing it. A held-back job stays enqueued with its attempt number unchanged, and the worker claims the next job it is allowed to run, so it never stalls the queue.

- **Concurrency keys.** A job with a concurrency key runs only while fewer jobs with that key are processing, across all nodes, than the key's Max. The key comes from `[Concurrency("smtp")]`, `.Concurrency("smtp")` in `AddJob` or `EnqueueOptions.ConcurrencyKey`. A key has a Max of 1, a mutex, until an operator sets another with `IThrottleManager.SetConcurrencyKeyMaxAsync` or on the dashboard's Throttles page.
- **Rate limits.** A job with a rate-limit key, from `[RateLimit("mail-api")]` or `.RateLimit("mail-api")`, starts only while fewer than N jobs with that key have started in the current window, across all nodes. `IThrottleManager.SetRateLimitAsync`, or the dashboard's Throttles page, sets N and the window, fixed (aligned to the store's clock) or sliding. Every start counts, retries and recovered runs included.
- **LongRunning.** A job marked `[LongRunning]` or `.LongRunning()` counts against the worker's `LongRunningLimit` as well as its concurrency, so long jobs cannot take every slot of a node.

A concurrency key such as `tenant:{TenantId}` is a template, filled from the job's property of that name when it is enqueued. An enqueue whose job lacks the property, or has it null, fails and stores nothing.

A Max or a rate limit lives in the store, so it holds for the whole cluster, applies to the next claim on every node without a redeploy, and survives restarts. Lowering one stops no running job: the next claim with the key waits until the jobs already running fall below it. A job counts towards its key while it is processing, until its run ends or its expired lease is recovered.

By default a worker drains its queues in strict order. Give it `QueueWeights` to claim from them in proportion to their weights instead. A queue with nothing to claim gives its turns to the others.

## Captured logs and progress

Bellhop keeps with the job every line a handler's run writes through the application's logger factory, whether through `ctx.Logger` or an `ILogger<T>` injected into the handler or its services. A line is kept when its level is at least `CapturedLogLevel` (Information by default) and the application's filter rules let it through. The lines still reach every other logging provider.

A line keeps its time, level, category, message, structured properties, exception and attempt; `ctx.Logger`'s category is the handler type's full name. Lines are stored as the run writes them, and all of them before the attempt's outcome is.

Turn capture off for one job type with `[CaptureLogs(false)]` or `ConfigureJob<T>(j => j.CaptureLogs(false))`, and for every job with `CapturedLogLevel = None`.

The limits of a job's log:

- It is one log across the job's attempts and holds at most `CapturedLogLimit` bytes (256 KB by default). The first lines are kept, and the first line that does not fit ends the log with a truncation mark. Each attempt that finds the log full logs event 2292 once.
- A line that cannot be read, because its formatter or a value's `ToString` throws, is kept in its place as a line that names only the exception's type.
- Lines are taken until the run has disposed its services, so a task the handler leaves running is captured only until then.

### Scope properties and filter rules

Every line written during a handler carries the scope properties `JobId`, `JobName`, `Attempt`, `Queue` and `CorrelationId` (null when the job has none), so any provider that reads scopes can attach them. Work the handler starts that outlives the run, such as a timer or a background loop, keeps these properties on its lines, but its lines are no longer captured.

Capture is the logging provider with the alias `BellhopJobLogs`, so ordinary filter rules apply to it alone, such as `Logging:BellhopJobLogs:LogLevel:System.Net.Http = Warning`.

> **Capture needs the logger factory's scopes.** It reads the job from them. So an application captures nothing when it turns scopes off or replaces the logger factory, as Serilog's `UseSerilog` or `AddSerilog` does without `writeToProviders`.

### Progress

A handler reports progress with `ctx.ReportProgressAsync(fraction, message)`, and the job stores the latest report. Once the handler has returned, a report it did not await that is still waiting to be written is dropped, so it never lands after the attempt's outcome.

The dashboard's job detail page shows the job's log, grouped by attempt and with a notice where it was cut, and its latest progress. Its JSON API gives them as the job's `log` and `progress`. While the page is open it streams new lines and progress as they are stored, and searches the log. The jobs list shows each job's progress bar. See [the job page](dashboard.md#the-job-page).

### Sensitive payload members

A payload member marked `[Sensitive]` is masked with `***` in the job's captured lines, failures and progress message. [Masking sensitive values](masking.md) says what is masked and where.

## Misfire

A recurring job misfires when its due instants pass while no worker could trigger it: every node was down, or busy past the instant.

An instant is on time when the trigger reaches it no more than `MisfireThreshold` (60 seconds) after it. An on-time instant runs, whatever the policy and however many other instants are due with it. One reached later is missed. A worker wakes for each instant of a job it triggers, even one sooner than `PollInterval`, so on a frequent schedule each pass usually finds one instant due.

There is no limit on how far back the trigger looks. After downtime of any length, the first trigger catches up according to the job's `MisfirePolicy`:

- `RunOnce`, the default: one run stands in for all the missed ones, the first on-time run or, when none is on time, a run for the newest due instant.
- `Skip`: missed instants are dropped; only on-time instants run.
- `RunAll`: one run for each of the newest due instants, up to `MaxRunAllOccurrences` (1 by default, at most 1000). On-time instants count towards it, and all run even beyond it.

`RunAll` with the default maximum of 1 runs only once. Its catch-up runs also overlap each other, so the default [overlap](#overlap) policy, `Skip`, would skip all but the first. For one run per missed hour, raise both limits:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/HourlyRollup.cs#misfire-run-all -->
```csharp
[JobName("hourly-rollup")]
[Recurring("hourly-rollup", "0 * * * *", MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 24, OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 24)]
public sealed record HourlyRollup : IJob;
```

Every miss is recorded, with the instants missed and dropped, logged (events 2127 to 2130) and raised as `IJobEvents.OnRecurringMissed`.

## Overlap

A recurring job overlaps when an occurrence falls due while an earlier one has not finished: its job is still scheduled, enqueued, processing, or failed and waiting for a retry. The `OverlapPolicy` decides:

- `Skip`, the default: the new occurrence starts nothing and is recorded as skipped.
- `Queue`: the new occurrence waits for the earlier one, up to `MaxQueuedOccurrences` waiting at once (1 by default); one more is skipped as QueueFull.
- `Allow`: the new occurrence runs beside the earlier one.
- `CancelPrevious`: the earlier job is cancelled, or its handler's token signalled if it is running, and the new occurrence starts. Until the earlier handler honours its token, both run.

Every decision is one atomic step in the store, so it holds however many nodes trigger at once.

## Time zones

A recurring schedule runs in UTC unless you ask for local time: `TimeMode.Local` with an IANA time zone id, such as `Europe/Berlin`. The machine's own time zone is never used, so every node computes the same instants.

Windows ids such as `W. Europe Standard Time` are refused on every platform, as is a zone given in UTC mode, so a forgotten `TimeMode.Local` cannot silently run in UTC. To set a zone in code:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/RecurringTimeZones.cs#time-zone-in-code -->
```csharp
bellhop.AddRecurring<NightlyReport>("nightly-report", "0 2 * * *", options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" });
```

When the clocks change, a cron schedule in local time behaves like this:

- A time the clocks skip over runs once, at the first moment after the gap: a 02:30 job runs at 03:00 on the night the clocks go forward. Several skipped times in one gap give one run.
- A time the clocks pass twice runs once, at its first instance: an hourly job does not run again in the repeated hour.

An interval schedule (`@every 01:00:00`) ignores time zones and clock changes. It runs at whole multiples of the interval counted from 1970-01-01 00:00 UTC, so an hourly interval does run twice in the repeated local hour.

## Validity windows

A recurring job can be limited to a validity window: `ActiveFrom` and `ActiveUntil`, instants in whole seconds, both included, either of them optional.

Outside the window the schedule's instants are not occurrences of the job at all: none is created on schedule and none is recorded as missed. The job's next run is its first instant in the window, or none once the window has ended. The job itself stays as it is, and widening the window later brings it back. To set a window in code:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/RecurringWindows.cs#validity-window -->
```csharp
bellhop.AddRecurring<NightlyReport>("year-end-report", "0 2 * * *", options: new RecurringJobOptions
{
    ActiveFrom = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
    ActiveUntil = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero),
});
```

The same options set a window through `IRecurringJobManager`, and [configuration](#recurring-jobs-in-configuration) sets one too.

- An instant is in the window by its due time. So an instant inside it that a late trigger reaches after the window has ended is caught up as the [misfire](#misfire) policy says. Use `Skip` for no run after `ActiveUntil` at all.
- Triggering a job now is never limited by its window.
- Changing a window counts as changing the schedule: the next run is computed again from now.

## Recurring jobs in configuration

Recurring jobs can also be declared in the configuration section `Bellhop:RecurringJobs`, one entry per job, named by its key:

```json
{
  "Bellhop": {
    "RecurringJobs": {
      "nightly-report": {
        "Job": "nightly-report",
        "Schedule": "0 2 * * *",
        "TimeMode": "Local",
        "TimeZone": "Europe/Berlin",
        "MisfirePolicy": "Skip",
        "ActiveFrom": "2026-12-01T00:00:00Z"
      }
    }
  }
}
```

`Job`, the job name of a registered job type, and `Schedule` are required. The other settings are optional and take the defaults of `RecurringJobOptions`: `TimeMode`, `TimeZone`, `MisfirePolicy`, `MaxRunAllOccurrences`, `OverlapPolicy`, `MaxQueuedOccurrences`, `OrphanPolicy`, `AllowRuntimeOverride`, `ActiveFrom`, `ActiveUntil`, and `Payload`, the job's JSON as text. Policies are written by name, and window bounds as instants with their offset. A setting Bellhop does not read is an error, so a misspelt one never silently falls back to its default.

A job in configuration is treated exactly like one in code:

- It is stored with origin `Configuration` and reconciled at start.
- It is orphaned, or removed under `OrphanPolicy` `Delete`, once no running worker node declares it.
- It cannot be removed while it is not orphaned, and its definition can be edited at runtime only when its entry sets `AllowRuntimeOverride`.
- A name is declared in code or in configuration, never both.

### Reloading the section

The section is read through `IOptionsMonitor`, so a reload applies without a restart, before the node's next heartbeat, at most one heartbeat interval later.

- Added and changed entries are stored as a start would store them.
- An unchanged entry writes nothing, so a runtime edit made under `AllowRuntimeOverride` lasts until the entry itself changes.
- A reload that changes no recurring job, such as another setting's, does nothing.
- A reload the store fails to take is applied at a later pass.

A reload with an invalid entry is not applied at all. The node keeps every job it declared before and logs `RecurringConfigurationRefused` (event 2173) once, and again only when the problems change. It tries the reload again at every pass, so one refused only because a runtime-defined job holds a name is applied once that job is removed. At start, the same invalid entry fails the start, naming the job.

## Namespaces

Several applications can share one store, each in a namespace of its own, named by `Bellhop:Namespace`. The name is `default` unless set, and is 1 to 32 lowercase letters, digits or underscores, starting with a letter. Every node of one application sets the same namespace.

What a namespace keeps to itself:

- **Jobs.** A node sees and claims only its namespace's jobs, even when another application has a handler for the same job name on the same queue. That holds while the other application has no node running too: its jobs wait for their own nodes. Their continuations, batches, results and index entries go with them. The client and the dashboard answer another namespace's job id exactly as an id that was never created.
- **Unique keys.** A key is held once per namespace, so two applications can each hold `charge-order:42`.
- **Recurring jobs.** Only a namespace's own nodes trigger, judge and orphan its recurring jobs, and their occurrences are jobs of that namespace.
- **Nodes.** Unroutable marking, `MinNodesAlive` and the dashboard count only the namespace's nodes.

What every namespace of the store shares, by name:

- **Queues.** Pausing a queue, or limiting its concurrency, applies to that queue in every namespace, and the limit counts every namespace's processing jobs.
- **The maintenance pause, throttles and alerts.** A concurrency key's Max and a rate limit count every namespace's jobs with the key. There is one notification lease and one set of rules for the store.
- **Recurring job names.** They are unique across the store: adding one whose name another application's namespace holds fails, naming the job but not that namespace.

The `IJobStore` and `IJobIndex` services, and every client and manager, work in the node's namespace. Jobs stored before an application set a namespace are the default namespace's; changing an application's namespace moves it to an empty one.

## Next steps

- [Testing your jobs](testing.md): the Bellhop.Testing harness, which runs jobs in a test on a fake clock.
- [Running in production](production.md): where to start before you deploy.
- [The dashboard](dashboard.md): its pages, launching jobs and managing recurring jobs.
- [Option reference](options.md): every option with its default and when to change it.
