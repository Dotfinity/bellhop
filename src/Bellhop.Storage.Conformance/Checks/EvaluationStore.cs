using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A store under the rule-evaluation checks (<see cref="NotificationEvaluationStoreChecks"/>,
/// <see cref="NotificationConditionStoreChecks"/>), which run the same on every store. Jobs, recurring jobs and nodes are
/// driven through the store's own members; each store adds only how its time passes, how it is opened in another
/// namespace, and what it needs before an evaluation can see every write made so far. The view owns the
/// <see cref="ConformanceStore"/> and disposes it.
/// </summary>
internal sealed class EvaluationStore(ConformanceStore conformance) : IAsyncDisposable
{
    /// <summary>The job name every job is created with, unless a check names its own.</summary>
    public const string Name = "PlainJob";

    /// <summary>The queue every job is created in, unless a check names its own.</summary>
    public const string Queue = "alert-work";

    /// <summary>The node every job is run, failed and moved by.</summary>
    public const string Runner = "runner";

    /// <summary>A lease that outlives every passing of time a check makes, but the 31 days of a retention check.</summary>
    public static readonly TimeSpan LongLease = TimeSpan.FromDays(1);

    /// <summary>The job lease of a claim that a check lets end, and of every other claim one that outlives the check.</summary>
    public static readonly TimeSpan ShortJobLease = TimeSpan.FromMinutes(1);

    public static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static readonly TimeSpan _longJobLease = TimeSpan.FromDays(2);

    /// <summary>The store under test, for what a check needs beyond the view.</summary>
    public ConformanceStore Conformance => conformance;

    /// <summary>The store in the default namespace.</summary>
    public IJobStore Store => conformance.Store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The store bound to <paramref name="namespaceName"/>, on the same storage.</summary>
    public Task<IJobStore> NamespaceAsync(string namespaceName) => conformance.ForNamespaceAsync(namespaceName, Ct);

    /// <summary>
    /// Lets at least <paramref name="time"/> of the store's time pass for everything it holds, and less than a second more.
    /// </summary>
    public Task PassTimeAsync(TimeSpan time) => conformance.PassTimeAsync(time, Ct);

    /// <summary>
    /// Drops every stored occurrence of the default namespace's recurring job, keeping their jobs, as no member of the
    /// store does: what a rule finds when an occurrence it would judge is gone.
    /// </summary>
    public Task RemoveOccurrencesAsync(string recurringName) => conformance.RemoveOccurrencesAsync(recurringName, Ct);

    /// <summary>
    /// Waits until an evaluation can see every write the store committed before this call, as
    /// <see cref="ConformanceStore.SettleAsync"/> does.
    /// </summary>
    public Task SettleAsync() => conformance.SettleAsync(Ct);

    public ValueTask DisposeAsync() => conformance.DisposeAsync();

    /// <summary>Takes the notification lease for <paramref name="node"/>; it must be free.</summary>
    public async Task<NotificationLease> LeaseAsync(string node = "a1", TimeSpan? duration = null)
    {
        var lease = await Store.TakeNotificationLeaseAsync(node, duration ?? LongLease, Ct);
        lease.Should().NotBeNull("the notification lease is free for {0}", node);
        return lease!;
    }

    /// <summary>The evaluation of <paramref name="rule"/> with the node's settings given.</summary>
    public static NotificationEvaluation Evaluation(NotificationRule rule, int cap = 1000, TimeSpan? nodeLostAfter = null, int maxFirings = 1000) => new()
    {
        Rule = rule,
        MaxDeliveriesPerCooldown = cap,
        NodeLostAfter = nodeLostAfter ?? TimeSpan.FromMinutes(5),
        MaxFirings = maxFirings,
    };

    /// <summary>Evaluates the rule under the lease, once every write so far can be seen; the lease must be held.</summary>
    public async Task<NotificationEvaluationResult> EvaluateAsync(
        NotificationLease lease, NotificationRule rule, int cap = 1000, TimeSpan? nodeLostAfter = null, int maxFirings = 1000, IJobStore? through = null)
    {
        await SettleAsync();
        var result = await (through ?? Store).EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule, cap, nodeLostAfter, maxFirings), Ct);
        result.Should().NotBeNull("{0} holds the lease", lease.Node);
        result!.Deliveries.Should().OnlyContain(d => d.Rule == rule.Name && !d.IsTest && !d.IsDigest && d.Node == lease.Node && d.Attempts == 0);
        return result;
    }

    /// <summary>Evaluates a rule version the store has no record of, which must start it and fire nothing.</summary>
    public async Task StartAsync(NotificationLease lease, NotificationRule rule, TimeSpan? nodeLostAfter = null, IJobStore? through = null)
    {
        var started = await EvaluateAsync(lease, rule, nodeLostAfter: nodeLostAfter, through: through);
        (started.Started, started.Deliveries.Count, started.More).Should().Be((true, 0, false), "the store had no record of {0}'s version", rule.Name);
    }

    /// <summary>The subjects of the deliveries an evaluation created, in creation order.</summary>
    public static IReadOnlyList<string> Subjects(NotificationEvaluationResult result) => [.. result.Deliveries.Select(d => d.Subject)];

    /// <summary>Every delivery the store holds, oldest first.</summary>
    public async Task<IReadOnlyList<NotificationDelivery>> DeliveriesAsync() => await Store.GetNotificationDeliveriesAsync(0, 100_000, Ct);

    public static NewJob Job(string name = Name, string queue = Queue, int maxAttempts = 1, string? concurrencyKey = null, string? rateLimitKey = null) =>
        new(name, "{\"To\":\"p1\",\"Count\":1}", queue, maxAttempts: maxAttempts, concurrencyKey: concurrencyKey, rateLimitKey: rateLimitKey);

    public static async Task<JobId> CreateAsync(IJobStore store, NewJob? job = null) =>
        (await store.CreateJobAsync(job ?? Job(), "client", Ct)).JobId;

    /// <summary>Claims the enqueued job by its id, under a job lease that outlives the check unless one is given.</summary>
    public static async Task<ClaimedJob> ClaimAsync(IJobStore store, JobId id, TimeSpan? lease = null)
    {
        var claimed = (await store.ClaimJobByIdAsync(id, Runner, lease ?? _longJobLease, Ct)).Claimed;
        claimed.Should().NotBeNull("job {0} is enqueued", id);
        return claimed!;
    }

    /// <summary>Creates a job with one attempt, claims it and fails it, which dead-letters it.</summary>
    public static async Task<JobId> DeadLetterAsync(IJobStore store, string name = Name)
    {
        var id = await CreateAsync(store, Job(name));
        await EndAttemptAsync(store, id, await ClaimAsync(store, id), JobTransitionReason.AttemptsExhausted, retry: false);
        return id;
    }

    /// <summary>Fails the claimed attempt for <paramref name="reason"/>: retried after no delay, or dead-lettered.</summary>
    public static async Task EndAttemptAsync(IJobStore store, JobId id, ClaimedJob claim, JobTransitionReason reason, bool retry) =>
        (await store.MarkJobFailedAsync(id, claim.LeaseToken, Runner, Failure, retry ? TimeSpan.Zero : null, reason, null, Ct)).Should().NotBeNull();

    /// <summary>Claims the enqueued job and fails the attempt, retried after no delay, which the next claim needs promoted.</summary>
    public async Task FailAndRetryAsync(IJobStore store, JobId id, JobTransitionReason reason = JobTransitionReason.Failed)
    {
        await EndAttemptAsync(store, id, await ClaimAsync(store, id), reason, retry: true);
        await PromoteAsync(store, id);
    }

    /// <summary>Promotes the failed job, whose retry is due, back to Enqueued.</summary>
    public async Task PromoteAsync(IJobStore store, JobId id)
    {
        await PassTimeAsync(TimeSpan.FromSeconds(1));
        (await store.PromoteDueJobsAsync(1000, TimeSpan.FromSeconds(1), Runner, Ct)).Promoted.Should().Contain(id, "job {0}'s retry is due", id);
    }

    /// <summary>Claims the enqueued job under a short lease, lets it end, and recovers it: the attempt is interrupted.</summary>
    public async Task InterruptAsync(IJobStore store, JobId id)
    {
        await ClaimAsync(store, id, ShortJobLease);
        await PassTimeAsync(ShortJobLease + TimeSpan.FromSeconds(1));
        var recovered = await store.RecoverExpiredLeasesAsync(1000, "recoverer", Ct);
        Enumerable.Range(0, recovered.Count).Select(i => recovered[i].Id).Should().Contain(id, "job {0}'s lease ended", id);
    }

    /// <summary>Claims the enqueued job and releases it, as a node does at shutdown: the attempt is taken back.</summary>
    public static async Task ReleaseAsync(IJobStore store, JobId id)
    {
        var claim = await ClaimAsync(store, id);
        (await store.ReleaseJobAsync(id, claim.LeaseToken, Runner, Ct)).Should().BeTrue();
    }

    public static async Task SucceedAsync(IJobStore store, JobId id) =>
        (await store.MarkJobSucceededAsync(id, (await ClaimAsync(store, id)).LeaseToken, Runner, null, Ct)).Should().NotBeNull();

    public static async Task RequeueAsync(IJobStore store, JobId id) =>
        (await store.RequeueJobAsync(id, "operator", JobState.DeadLettered, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued, "job {0} is dead-lettered", id);

    public static Task HeartbeatAsync(IJobStore store, string node) => store.RecordHeartbeatAsync(new NodeHeartbeat(node, [Name]), Ct);

    /// <summary>An active hourly recurring job of PlainJob, next due at <paramref name="nextRunAt"/>.</summary>
    public static RecurringJobRecord Recurring(string name, DateTimeOffset nextRunAt, RecurringJobState state = RecurringJobState.Active) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = state,
        JobName = Name,
        Schedule = "0 * * * *",
        NextRunAt = nextRunAt,
    };

    public static NewOccurrence Occurrence(string recurringName, DateTimeOffset scheduledFor) =>
        new(recurringName, Job(queue: Queue), OverlapPolicy.Skip, 1, scheduledFor);

    public static async Task<RecurringJobRecord> AddRecurringAsync(IJobStore store, RecurringJobRecord job)
    {
        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue("{0} is not stored yet", job.Name);
        return (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == job.Name);
    }

    /// <summary>Writes the recurring job as read; the write must land. Returns the miss it recorded, if any.</summary>
    public static async Task<RecurringJobWriteResult> WriteAsync(IJobStore store, RecurringJobWrite write)
    {
        var result = await store.WriteRecurringJobAsync(write, Runner, Ct);
        result.Should().NotBeNull("nothing else writes {0}", write.Read.Name);
        return result!;
    }

    /// <summary>
    /// Records a miss of the recurring job, adding it first when it is not stored: due now for a trigger (whose misfire
    /// policy dropped the instant), in an hour or more for a schedule change or a pause. Each write leaves the job's next
    /// run in the future, or the job paused, so no rule finds it not started.
    /// </summary>
    public static async Task<RecurringMiss> RecordMissAsync(IJobStore store, string name, RecurringMissDropReason by = RecurringMissDropReason.ScheduleChange)
    {
        // A trigger lands only once the job is due, so a job its miss is recorded for is added due now.
        var read = (await store.GetRecurringJobsAsync(Ct)).SingleOrDefault(j => j.Name == name)
            ?? await AddRecurringAsync(store, Recurring(name, by == RecurringMissDropReason.MisfirePolicy ? await WholeSecondAsync(store) : await NextHourAsync(store)));
        var due = read.NextRunAt!.Value;
        var missed = new MissedInstants(due, due, 1, 1, by);
        var write = by switch
        {
            RecurringMissDropReason.MisfirePolicy => RecurringJobWrite.Trigger(read, due.AddHours(1), null, [], missed),
            RecurringMissDropReason.Paused => new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, missed: missed),
            _ => new RecurringJobWrite(read, read with { NextRunAt = due.AddHours(1) }, missed: missed),
        };
        var miss = (await WriteAsync(store, write)).Miss;
        miss.Should().NotBeNull("the write recorded the instant it missed");
        return miss!;
    }

    /// <summary>The store's time, to the whole second, so every store keeps a time made from it exactly.</summary>
    public static async Task<DateTimeOffset> WholeSecondAsync(IJobStore store)
    {
        var now = await store.GetUtcNowAsync(Ct);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    /// <summary>The whole hour after the store's time, at least an hour away.</summary>
    public static async Task<DateTimeOffset> NextHourAsync(IJobStore store)
    {
        var now = await store.GetUtcNowAsync(Ct);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerHour), TimeSpan.Zero).AddHours(2);
    }

    /// <summary>The stored recurring job of that name.</summary>
    public static async Task<RecurringJobRecord> ReadRecurringAsync(IJobStore store, string name) =>
        (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == name);

    /// <summary>The store's time, to the whole second, so every store keeps a time made from it exactly.</summary>
    public Task<DateTimeOffset> NowAsync() => WholeSecondAsync(Store);
}
