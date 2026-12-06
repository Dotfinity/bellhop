# Bellhop API reference

Namespaces: `Bellhop` (builder, every store's `Use…` method, options, `EnqueueOptions`,
`DuplicatePolicy`, `PermanentJobFailureException`), `Bellhop.Jobs` (the job contract, `IJobClient`,
`JobState`, `ContinuationCondition`, batches and chains), `Bellhop.Attributes`, `Bellhop.Scheduling`
(recurring jobs, `TimeMode`, `MisfirePolicy`, `OverlapPolicy`), `Bellhop.Queues`, `Bellhop.Throttling`, `Bellhop.Execution` (middleware, retry
policy), `Bellhop.Events`, `Bellhop.Serialization`. `AddBellhop` is in
`Microsoft.Extensions.DependencyInjection` and `MapBellhopDashboard` in
`Microsoft.AspNetCore.Builder`, so they need no `using`.

## Contents

- [The job contract](#the-job-contract)
- [Attributes](#attributes)
- [JobContext](#jobcontext)
- [The builder](#the-builder)
- [IJobClient](#ijobclient)
- [EnqueueOptions and unique keys](#enqueueoptions-and-unique-keys)
- [Continuations, chains and batches](#continuations-chains-and-batches)
- [Results and waiting](#results-and-waiting)
- [Recurring jobs](#recurring-jobs)
- [Queues, concurrency keys and rate limits](#queues-concurrency-keys-and-rate-limits)
- [Retries](#retries)
- [Middleware and events](#middleware-and-events)

## The job contract

```csharp
public interface IJob;
public interface IJob<TResult>;      // a job type implements IJob or one IJob<TResult>, never both

public interface IJobHandler<TJob> where TJob : IJob
{
    Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct);
}

public interface IJobHandler<TJob, TResult> where TJob : IJob<TResult>
{
    Task<TResult> HandleAsync(TJob job, JobContext ctx, CancellationToken ct);
}
```

One handler per job type. `JobId` is a record with a `Value` of 1 to 64 characters from `a-z`,
`0-9`, `-` and `_`. `JobState` is `Scheduled`, `Enqueued`, `Processing`, `Succeeded`, `Failed`
(waiting for a retry), `DeadLettered`, `Cancelled`, `Awaiting` (a continuation whose parent has
not finished) or `Unroutable`.

An idempotent handler, the shape every handler with a side effect should have:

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

## Attributes

All on the job type unless noted. The same settings exist fluently on
`bellhop.ConfigureJob<TJob>(job => job.Queue("x").Retry(3)...)`; a fluent value wins over the
attribute, and a per-call `EnqueueOptions` value wins over both.

| Attribute | Effect |
|---|---|
| `[JobName(name)]` | The stored identity. `Aliases` lists earlier names still accepted; `Display` is the dashboard label. |
| `[Queue(name)]` | The queue. Default `"default"`. A worker runs a queue only when it lists it. |
| `[Priority(int)]` | Order within the queue; higher runs first. |
| `[Retry(maxAttempts)]` | Attempts including the first. `DelaySeconds = new[] { 5, 30 }` sets the delays. |
| `[Timeout(seconds)]` | Per-attempt timeout as an `int`: `[Timeout(120)]`. Default 5 minutes. |
| `[Unique(Policy = DuplicatePolicy.X)]` | What a duplicate unique key does. The key itself comes from `EnqueueOptions.UniqueKey`. |
| `[Concurrency(key)]` | At most one running job per key across all nodes (raise the max with `IThrottleManager`). `"tenant:{TenantId}"` fills `{TenantId}` from the job's property. |
| `[RateLimit(key)]` | Names a rate-limit key; no effect until `IThrottleManager.SetRateLimitAsync` sets a limit. |
| `[LongRunning]` | Counts against the worker's `LongRunningLimit`, so long jobs cannot take every slot. |
| `[CaptureLogs(bool)]` | Turns per-job log capture on or off for the type. |
| `[Tag(tag)]` | Repeatable. `key` or `key:value`, searchable on the dashboard. |
| `[Sensitive]` | On a property, field or parameter: masked as `***` on the dashboard and in captured logs. |
| `[Recurring(name, schedule)]` | Repeatable. See [Recurring jobs](#recurring-jobs). |

## JobContext

Passed to every handler as `ctx`.

- Identity: `JobId`, `JobName`, `Queue`, `Tags`, `ParentId`, `BatchId`, `CorrelationId`.
- Attempt: `Attempt` (counts from 1), `MaxAttempts`. `ctx.Attempt == ctx.MaxAttempts` is the last try.
- Times: `EnqueuedAt`, `ScheduledAt`.
- `Logger`: an `ILogger` whose entries are captured with the job and shown on the dashboard.
- `Parameters`: per-job values that survive retries: `Get<T>(key)`, `TryGet<T>(key, out value)`, `Set<T>(key, value)`.
- `Task ReportProgressAsync(double fraction, string? message = null)`: `fraction` from 0 to 1.
- `Task AddTagAsync(string tag, CancellationToken ct = default)`.

Services that are not the handler can read the current context from `IJobContextAccessor`.

## The builder

`services.AddBellhop(bellhop => ...)`; repeated calls configure the same instance. The methods chain.

| Method | Purpose |
|---|---|
| `UsePostgres` / `UseSqlServer` / `UseSqlite` / `UseRedis` / `UseInMemoryStore()` | The store. Exactly one. |
| `AddWorker(worker => ...)` | Run jobs here; also registers the client. |
| `AddClient()` | Enqueue only: `IJobClient`, `IQueueManager`, `IThrottleManager`, `IRecurringJobManager`. |
| `AddJobsFromAssemblyContaining<T>()` | Register every handler in `T`'s assembly, by reflection. |
| `AddJob<TJob, THandler>()` | Register one job; trim-safe. |
| `ConfigureJob<TJob>(job => ...)` | Fluent job settings. |
| `Configure(options => ...)` | `BellhopOptions`; code wins over the `Bellhop` configuration section. |
| `AddRecurring<TJob>(name, schedule, job, options)` | A recurring job in code. |
| `UseMiddleware<T>()` | Job middleware, optionally with a `Func<Type, bool>` filter on job types. |
| `AddAlerts(...)`, `AddHttpJobs()` | Alert rules and channels; jobs that call a URL. See `docs/production.md` and `docs/concepts.md`. |

## IJobClient

```csharp
Task<EnqueueResult> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default);
Task<IReadOnlyList<EnqueueResult>> EnqueueManyAsync<TJob>(IEnumerable<TJob> jobs, Func<TJob, EnqueueOptions?>? options = null, CancellationToken ct = default);
Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, DateTimeOffset at, EnqueueOptions? options = null, CancellationToken ct = default);
Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, TimeSpan delay, EnqueueOptions? options = null, CancellationToken ct = default);

Task<JobInfo?> GetAsync(JobId jobId, CancellationToken ct = default);
Task<T?> GetResultAsync<T>(JobId jobId, CancellationToken ct = default);
Task<JobInfo?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken ct = default);

Task<JobState?> CancelAsync(JobId jobId, CancellationToken ct = default);
Task<bool> RequeueAsync(JobId jobId, CancellationToken ct = default);
Task<DeadLetterRequeueResult> RequeueDeadLetteredAsync(DeadLetterFilter filter, CancellationToken ct = default);
Task<bool> DeleteAsync(JobId jobId, CancellationToken ct = default);

Task<EnqueueResult> ContinueWithAsync<TJob>(JobId parentId, TJob job, ContinuationCondition condition, EnqueueOptions? options = null, CancellationToken ct = default);
Task<IReadOnlyList<EnqueueResult>> ChainAsync(IReadOnlyList<ChainStep> steps, CancellationToken ct = default);
Task<BatchResult> CreateBatchAsync(string name, IReadOnlyList<BatchJob> jobs, IReadOnlyList<BatchContinuation>? continuations = null, CancellationToken ct = default);
Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct = default);
```

`EnqueueResult` is `(JobId JobId, bool WasDuplicate)`. Because `options` comes before `ct`, pass the
token by name when there are no options: `EnqueueAsync(job, ct: ct)`.

Behaviour worth knowing:

- Every call returns once the store has the job. None waits for the job to run.
- `EnqueueManyAsync` is one round-trip and all-or-nothing.
- `CancelAsync` cancels a job that has not started at once. For a running job it cancels the
  handler's `ct` within about a second; a handler that ignores it and returns normally still
  succeeds. Cancelling cascades to continuations.
- `RequeueAsync` works on succeeded, dead-lettered and cancelled jobs, and restarts at attempt 0.
- `DeleteAsync` refuses a running job; cancel it first.
- An unregistered job type throws `InvalidOperationException`.

## EnqueueOptions and unique keys

Init-only properties: `Queue`, `Priority`, `UniqueKey`, `DuplicatePolicy`, `Tags`, `Timeout`,
`MaxAttempts`, `RetryDelays`, `ConcurrencyKey`, `Transaction`.

```csharp
var result = await jobs.EnqueueAsync(
    new SyncCustomer(customerId),
    new EnqueueOptions
    {
        Queue = "integrations",
        UniqueKey = $"sync-customer:{customerId}",
        Tags = ["crm"],
        Timeout = TimeSpan.FromMinutes(2),
    },
    ct);
```

A unique key is held while its job is active (not yet succeeded, dead-lettered or cancelled).
A second enqueue with the same key follows `DuplicatePolicy`: `Ignore` (default: nothing is stored,
`WasDuplicate` is true and `JobId` is the existing job's), `Error` (throws `DuplicateJobException`)
or `ReplaceSchedule` (moves the existing scheduled job to the new time, otherwise like `Ignore`). Put the business identity in the key
(`"charge-order:{orderId}"`), not a random value.

`Transaction` takes the `DbTransaction` the job should commit with; see transactional enqueue in
[hosting.md](hosting.md#transactional-enqueue).

## Continuations, chains and batches

A continuation waits in `Awaiting` until its parent finishes:

```csharp
var charge = await jobs.EnqueueAsync(new ChargeOrder(orderId), ct: ct);
// Awaits the charge: enqueued once it has succeeded, cancelled if it is cancelled.
var receipt = await jobs.ContinueWithAsync(charge.JobId, new SendReceipt(orderId), ContinuationCondition.OnSuccess, ct: ct);
```

`ContinuationCondition`: `OnSuccess`, `OnFailure` (the parent was dead-lettered), `OnCompletion`
(either). `OnBatchSucceeded` and `OnBatchCompleted` are for batch continuations only.

`ChainAsync([new ChainStep(jobA), new ChainStep(jobB), ...])` stores a sequence in one step; each
step runs when the one before it has succeeded.

A batch stores many jobs and what follows all of them, in one step:

```csharp
// Stored in one step: the quotes, and the charge that awaits all of them.
var batch = await jobs.CreateBatchAsync(
    $"quotes of order {orderId}",
    [.. parcelsPerShipment.Select(parcels => new BatchJob(new QuoteShipping(parcels)))],
    [new BatchContinuation(new ChargeOrder(orderId), ContinuationCondition.OnBatchSucceeded)],
    ct);
```

`ChainStep`, `BatchJob` and `BatchContinuation` each take the job and optional `EnqueueOptions`.
A parent's result is not passed to its continuation: put the ids it needs in its own payload, or
read the parent's result with `GetResultAsync<T>(ctx.ParentId!, ct)`.

A continuation waits through its parent's retries. One added to a parent that has already
finished is decided at once, as if the parent had just finished; one added to a parent id no
stored job has (never existed, deleted, or removed by retention) throws `ParentJobNotFoundException`.
An `OnSuccess` continuation of a dead-lettered parent keeps awaiting, as the parent can be requeued.

**Repeating "enqueue, then continue".** A parent can have any number of continuations, and
`ContinueWithAsync` does not know yours is a repeat. When the code runs twice for the same order,
the second `EnqueueAsync` returns the first job's id with `WasDuplicate` set, and a plain second
`ContinueWithAsync` on that id stores a second receipt job. Give the continuation a unique key of
its own, so the repeat creates nothing while the first is still active:

```csharp
var charge = await jobs.EnqueueAsync(new ChargeOrder(orderId), new EnqueueOptions { UniqueKey = $"charge-order:{orderId}" }, ct);
var receipt = await jobs.ContinueWithAsync(
    charge.JobId,
    new SendReceipt(orderId),
    ContinuationCondition.OnSuccess,
    new EnqueueOptions { UniqueKey = $"send-receipt:{orderId}" },
    ct);
```

Do not skip the continuation because `charge.WasDuplicate` is true: the first caller may have
failed between its two calls, and the receipt would then never be created. A unique key is held
only while its job is active, so a repeat after both jobs have finished creates and runs them
again; the handlers' own idempotency is what covers that. To store parent and continuation
together or not at all, use `ChainAsync`.

Upgrade every node before first using continuations, chains or batches: an older node cannot run them.

## Results and waiting

A job that implements `IJob<TResult>` stores what its handler returns:

```csharp
public sealed record QuoteShipping(int Parcels) : IJob<decimal>;
```

```csharp
// Returns as soon as the quote has finished, on this node or another, or once a minute has passed.
var job = await jobs.WaitForCompletionAsync(quote.JobId, TimeSpan.FromMinutes(1), ct);
decimal? price = job?.State == JobState.Succeeded ? await jobs.GetResultAsync<decimal>(quote.JobId, ct) : null;
```

`WaitForCompletionAsync` returns the job as it is when the timeout passes, so check `State`.
`GetResultAsync` throws `JobNotFoundException`, `JobNotFinishedException` or
`JobResultNotStoredException` (all `InvalidOperationException`). Results are limited to 1 MB.
Do not block a web request on a job as a habit: return the `JobId` and let the caller poll.

## Recurring jobs

Three ways to declare one; a name may be declared in code or in configuration, never both.

1. `[Recurring(name, schedule, ...)]` on the job type, for a job with no payload values.
2. `bellhop.AddRecurring<TJob>(name, schedule, job, options)`:

```csharp
bellhop.AddRecurring<SendDailyDigest>("daily-digest", "0 8 * * 1-5", options: new RecurringJobOptions
{
    TimeMode = TimeMode.Local,
    TimeZone = "Europe/Berlin",
    MisfirePolicy = MisfirePolicy.Skip,
    OverlapPolicy = OverlapPolicy.Queue,
});
```

3. Configuration section `Bellhop:RecurringJobs`, reloaded on change:

```json
{
  "Bellhop": {
    "RecurringJobs": {
      "nightly-report": {
        "Job": "nightly-report",
        "Schedule": "0 2 * * *",
        "TimeMode": "Local",
        "TimeZone": "Europe/Berlin",
        "MisfirePolicy": "Skip"
      }
    }
  }
}
```

Schedules: a cron string of 5 fields (minute first) or 6 (second first), `@every hh:mm:ss`,
`Cron.Minutely()` / `Hourly()` / `Daily()` / `Weekly()` / `Monthly()`, `Schedule.Every(TimeSpan)`,
or your own `ISchedule`.

`RecurringJobOptions` (the attribute has the same named properties except the window):

| Option | Values | Meaning |
|---|---|---|
| `TimeMode`, `TimeZone` | `Utc` (default) / `Local` + an IANA id | Cron is read in UTC unless `Local`. Windows zone ids are refused. |
| `MisfirePolicy` | `RunOnce`, `Skip`, `RunAll` | What happens to occurrences missed while no node was up. |
| `OverlapPolicy` | `Skip`, `Queue`, `Allow`, `CancelPrevious` | What happens when the last run is still going. |
| `ActiveFrom`, `ActiveUntil` | instants | The validity window. |
| `OrphanPolicy` | `Orphan`, `Delete` | What happens to a stored recurring job no longer declared. |

At run time, inject `IRecurringJobManager`: `AddAsync`, `AddOrUpdateAsync`, `RemoveAsync`,
`TriggerAsync(name)` (run now), `PauseAsync`, `ResumeAsync`, `ListAsync`,
`GetNextOccurrencesAsync`, `GetLastOutcomeAsync`.

An occurrence creates one job however many nodes run, so do not guard a recurring job with your
own "only on one node" check.

## Queues, concurrency keys and rate limits

- A worker's `Queues` lists what it runs, in strict order unless `QueueWeights` is set. Setting it
  replaces the default, so list `"default"` too when the worker should still run it. A job in a
  queue no worker lists is never claimed, so add each new queue name to a worker.
- `IQueueManager`: `PauseAsync(queue)`, `ResumeAsync(queue)`, `SetConcurrencyLimitAsync(queue, int?)`,
  `StartMaintenanceAsync` / `EndMaintenanceAsync`, `GetControlsAsync`.
- `IThrottleManager`: `SetConcurrencyKeyMaxAsync(key, int?)`,
  `SetRateLimitAsync(key, new RateLimit(limit, window, RateLimitWindow.Fixed))`, `GetThrottlesAsync`.
- Both are enforced across the cluster when a job is claimed. A held-back job stays enqueued and
  does not block the jobs behind it.

To serialize work per customer, prefer `[Concurrency("customer:{CustomerId}")]` over a lock in the handler.

## Retries

Order of precedence: `EnqueueOptions.MaxAttempts` / `RetryDelays`, then `ConfigureJob`, then
`[Retry]`, then `BellhopOptions.MaxAttempts` / `RetryDelays`. Delays get ±20 % jitter (none in the test harness). After the last attempt the job is
dead-lettered, kept 30 days, and can be requeued from the dashboard or with `RequeueAsync`.

To decide per exception, register an `IRetryPolicy` (`bool ShouldRetry(RetryContext context)`, with
`Exception`, `Attempt`, `MaxAttempts`, `JobName`, `Queue`) in DI, or throw
`PermanentJobFailureException` from the handler.

## Middleware and events

```csharp
public interface IJobMiddleware
{
    Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next);
}
```

`JobExecutionContext` has `Context` (the `JobContext`), `Job`, `JobType`, `Parameters`, `Services`
(the run's scope) and `CancellationToken`. Call `await next(ctx)` to continue. Returning without
calling `next` marks the job **succeeded**; throw to fail it. Register with
`bellhop.UseMiddleware<T>()`.

`IEnqueueMiddleware.OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct)` runs on every
enqueue and must be a singleton.

`IJobEvents` has `OnEnqueued`, `OnStarted`, `OnSucceeded`, `OnFailed`, `OnDeadLettered`,
`OnCancelled` and `OnRecurringMissed`, all optional. Events are for observation; for work that must
follow a job, use a continuation.

Worked examples of middleware (a distributed `[Lock]`, a mediator bridge) are in `docs/recipes.md`.
