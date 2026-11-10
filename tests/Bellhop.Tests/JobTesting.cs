using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests;

/// <summary>
/// A started host with the client, and the worker when asked, on a store the test gives it. Its own clock is a fake
/// that only the test moves, and everything it logs, at every level, is captured.
/// </summary>
internal sealed class JobNode : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The queue a worker started without claims drains: no test job is ever in it.</summary>
    public const string NoClaimsQueue = "no-jobs-here";

    private JobNode(IHost host, ObservedStore store, FakeTimeProvider clock, CapturingLoggerProvider logs)
    {
        Host = host;
        Store = store;
        Clock = clock;
        Logs = logs;
    }

    public IHost Host { get; }

    /// <summary>The store as this node sees it; it counts this node's calls.</summary>
    public ObservedStore Store { get; }

    /// <summary>The node's own clock, which paces the worker but decides no due time.</summary>
    public FakeTimeProvider Clock { get; }

    public CapturingLoggerProvider Logs { get; }

    public IJobClient Client => Host.Services.GetRequiredService<IJobClient>();

    public TimeSpan PollInterval => Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval;

    public TimeSpan LeaseDuration => Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.LeaseDuration;

    /// <summary>How often the worker sends a heartbeat and runs the Unroutable sweep.</summary>
    public TimeSpan HeartbeatInterval => HeartbeatDuty.IntervalFor(Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value);

    /// <summary>The node's id, as claims and transitions record it.</summary>
    public string Id => Host.Services.GetRequiredService<NodeIdentity>().Id;

    /// <param name="claims">
    /// False gives the worker only <see cref="NoClaimsQueue"/> to drain, so it runs its duties but claims no job.
    /// </param>
    public static async Task<JobNode> StartAsync(
        IJobStore store,
        bool worker = false,
        bool client = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null,
        bool claims = true)
    {
        var node = Create(store, worker, client, configure, configuration, clock, claims);
        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        return node;
    }

    /// <summary>Builds the node without starting it.</summary>
    public static JobNode Create(
        IJobStore store,
        bool worker = false,
        bool client = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null,
        bool claims = true)
    {
        var observed = store as ObservedStore ?? new ObservedStore(store);
        var nodeClock = new FakeTimeProvider(clock ?? Start);
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(configuration);
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddSingleton<TimeProvider>(nodeClock);
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UseStore(observed)
                .AddJob<PlainJob, PlainJobHandler>()
                .AddJob<BlobJob, NoopHandler<BlobJob>>()
                .AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>()
                .AddJob<AttributedJob, NoopHandler<AttributedJob>>()
                .AddJob<BareJob, NoopHandler<BareJob>>();
            if (worker)
            {
                bellhop.AddWorker(claims ? null : o => o.Queues = [NoClaimsQueue]);
            }
            else if (client)
            {
                bellhop.AddClient();
            }

            configure?.Invoke(bellhop);
        });

        return new JobNode(builder.Build(), observed, nodeClock, logs);
    }

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    /// <summary>
    /// Moves the node's clock on until two more promotion passes have reached the store, so at least one of them read
    /// the store's clock after this call began.
    /// </summary>
    public Task RunPromotionAsync() => RunPromotionAsync([this]);

    public static Task RunPromotionAsync(IReadOnlyList<JobNode> nodes) =>
        RunTwoMorePassesAsync(nodes, n => n.Store.PromoteCalls, n => n.PollInterval, "every worker node ran promotion");

    /// <summary>
    /// Moves each node's clock on until two more Unroutable sweeps of each have reached the store, so at least one whole
    /// pass, its heartbeat included, began after this call did.
    /// </summary>
    public Task RunHeartbeatsAsync() => RunHeartbeatsAsync([this]);

    public static Task RunHeartbeatsAsync(IReadOnlyList<JobNode> nodes) =>
        RunTwoMorePassesAsync(nodes, n => n.Store.SweepCalls, n => n.HeartbeatInterval, "every worker node ran a whole heartbeat pass");

    /// <summary>
    /// Moves on the clock of each node that has not yet made two more calls, and only of those, so a node that has made
    /// them is left waiting for its next pass while a slower one catches up, and is idle when this returns.
    /// </summary>
    private static Task RunTwoMorePassesAsync(IReadOnlyList<JobNode> nodes, Func<JobNode, int> calls, Func<JobNode, TimeSpan> interval, string what)
    {
        var before = nodes.Select(calls).ToList();
        bool Done(int i) => calls(nodes[i]) >= before[i] + 2;
        return Eventually.Async(
            () => Enumerable.Range(0, nodes.Count).All(Done),
            what,
            () =>
            {
                for (var i = 0; i < nodes.Count; i++)
                {
                    if (!Done(i))
                    {
                        nodes[i].Clock.Advance(interval(nodes[i]));
                    }
                }
            });
    }

    /// <summary>Moves the node's clock on until two more heartbeats, failed or not, have reached the store.</summary>
    public Task RunHeartbeatsOrFailuresAsync()
    {
        var before = Store.HeartbeatCalls;
        return Eventually.Async(() => Store.HeartbeatCalls >= before + 2, "the node tried two more heartbeats", () => Clock.Advance(HeartbeatInterval));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Host.StopAsync(CancellationToken.None);
        }
        finally
        {
            Host.Dispose();
        }
    }
}

/// <summary>Waits, in real time, for something the node does in the background.</summary>
internal static class Eventually
{
    public static async Task Async(Func<bool> condition, string what, Action? meanwhile = null, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            meanwhile?.Invoke();
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>A store's clock that a test sets to any time, backwards included.</summary>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    private long _ticks = now.UtcTicks;

    public DateTimeOffset Now
    {
        get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
    }

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// Passes every call to a store and counts the ones a test watches. A test can make the job calls fail, hold creation
/// until it lets it go, or report other capabilities.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The store it wraps is owned by the test.")]
internal sealed class ObservedStore(IJobStore inner) : IJobStore
{
    private readonly ConcurrentDictionary<string, int> _claimsAnswered = new(StringComparer.Ordinal);
    private int _promoteCalls;
    private int _capabilityReads;
    private int _claimCalls;
    private int _renewCalls;
    private int _completionCalls;
    private int _heartbeatCalls;
    private int _sweepCalls;
    private int _returnCalls;
    private int _failureCalls;

    public IJobStore Inner => inner;

    public int PromoteCalls => Volatile.Read(ref _promoteCalls);

    public int CapabilityReads => Volatile.Read(ref _capabilityReads);

    public int ClaimCalls => Volatile.Read(ref _claimCalls);

    /// <summary>The claim calls of <paramref name="node"/> that have answered or thrown.</summary>
    public int ClaimsAnsweredBy(string node) => _claimsAnswered.GetValueOrDefault(node);

    public int RenewCalls => Volatile.Read(ref _renewCalls);

    public int CompletionCalls => Volatile.Read(ref _completionCalls);

    public int HeartbeatCalls => Volatile.Read(ref _heartbeatCalls);

    public int SweepCalls => Volatile.Read(ref _sweepCalls);

    public int ReturnCalls => Volatile.Read(ref _returnCalls);

    /// <summary>Thrown by RecordHeartbeatAsync instead of recording the heartbeat.</summary>
    public Exception? HeartbeatFailure { get; set; }

    /// <summary>Thrown by ReturnUnroutableJobsAsync instead of returning jobs.</summary>
    public Exception? ReturnFailure { get; set; }

    /// <summary>Thrown by MarkUnroutableJobsAsync instead of marking jobs.</summary>
    public Exception? SweepFailure { get; set; }

    /// <summary>Awaited by MarkUnroutableJobsAsync before it marks jobs.</summary>
    public Task? HoldSweep { get; set; }

    /// <summary>Thrown by MarkUnroutableJobsAsync after the inner store has marked the jobs, as when the answer is lost.</summary>
    public Exception? SweepAnswerLost { get; set; }

    /// <summary>How many times MarkJobFailedAsync was called.</summary>
    public int FailureCalls => Volatile.Read(ref _failureCalls);

    /// <summary>Thrown by MarkJobFailedAsync instead of marking the job.</summary>
    public Exception? FailureWriteFailure { get; set; }

    /// <summary>Called with each failure write's job, delay and reason, before the inner store marks the job.</summary>
    public Action<JobId, TimeSpan?, JobTransitionReason>? OnFailure { get; set; }

    /// <summary>Called with the parameters of each failure write, before the inner store marks the job.</summary>
    public Action<IReadOnlyDictionary<string, string>?>? OnFailureParameters { get; set; }

    /// <summary>Called with each failure write's job and result, once the inner store has answered.</summary>
    public Action<JobId, bool>? OnFailed { get; set; }

    /// <summary>Thrown by ClaimJobAsync instead of claiming.</summary>
    public Exception? ClaimFailure { get; set; }

    /// <summary>Thrown by RenewLeaseAsync instead of renewing.</summary>
    public Exception? RenewFailure { get; set; }

    /// <summary>Thrown by MarkJobSucceededAsync instead of marking the job.</summary>
    public Exception? CompletionFailure { get; set; }

    /// <summary>The traceparent claimed jobs are handed out with instead of their own, as from a store another writer corrupted.</summary>
    public string? CorruptTraceParent { get; init; }

    /// <summary>
    /// The parameters claimed jobs are handed out with, from their own, as from a store another writer corrupted or one
    /// that reads a missing map as null.
    /// </summary>
    public Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>?>? CorruptParameters { get; init; }

    /// <summary>The retry delays claimed jobs are handed out with instead of their own, as from a store another writer corrupted.</summary>
    public IReadOnlyList<TimeSpan>? CorruptRetryDelays { get; init; }

    /// <summary>Called with each claim's result, once the inner store has answered.</summary>
    public Action<ClaimedJob?>? OnClaim { get; set; }

    /// <summary>Called with each renewal's job and result, once the inner store has answered.</summary>
    public Action<JobId, DateTimeOffset?>? OnRenew { get; set; }

    /// <summary>
    /// Awaited by RenewLeaseAsync once the inner store has renewed, with the call's token, so a renewal can be cancelled
    /// after it made its change.
    /// </summary>
    public Task? HoldRenewal { get; set; }

    /// <summary>Called on each completion, before the inner store marks the job.</summary>
    public Action<JobId>? OnCompletion { get; set; }

    /// <summary>Called with the parameters of each completion, before the inner store marks the job.</summary>
    public Action<IReadOnlyDictionary<string, string>?>? OnCompletionParameters { get; set; }

    /// <summary>Called with each completion's job and result, once the inner store has answered.</summary>
    public Action<JobId, bool>? OnCompleted { get; set; }

    /// <summary>The capabilities to report instead of the inner store's.</summary>
    public StoreCapabilities? Capabilities { get; init; }

    /// <summary>Thrown by CreateJobAsync instead of storing the job.</summary>
    public Exception? CreateFailure { get; set; }

    /// <summary>Thrown by GetJobAsync and GetJobHistoryAsync.</summary>
    public Exception? ReadFailure { get; set; }

    /// <summary>Thrown by PromoteDueJobsAsync instead of promoting.</summary>
    public Exception? PromoteFailure { get; set; }

    /// <summary>Awaited by CreateJobAsync before it stores the job.</summary>
    public Task? HoldCreation { get; set; }

    /// <summary>Called on each promotion, before the inner store promotes.</summary>
    public Action? OnPromote { get; set; }

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => inner.GetUtcNowAsync(ct);

    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => inner.GetSchemaAsync(ct);

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => inner.MigrateAsync(ct);

    public async Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _capabilityReads);
        return Capabilities ?? await inner.GetCapabilitiesAsync(ct);
    }

    public async Task<JobId> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        if (HoldCreation is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        return await inner.CreateJobAsync(job, node, ct);
    }

    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) =>
        ReadFailure is { } failure ? Task.FromException<JobInfo?>(failure) : inner.GetJobAsync(jobId, ct);

    public async Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, string node, CancellationToken ct)
    {
        try
        {
            OnPromote?.Invoke();
            if (PromoteFailure is { } failure)
            {
                throw failure;
            }

            return await inner.PromoteDueJobsAsync(maxCount, node, ct);
        }
        finally
        {
            Interlocked.Increment(ref _promoteCalls);
        }
    }

    public async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        Interlocked.Increment(ref _claimCalls);
        try
        {
            if (ClaimFailure is { } failure)
            {
                throw failure;
            }

            return await CallAsync(async () => Corrupt(await inner.ClaimJobAsync(claim, ct)), OnClaim);
        }
        finally
        {
            if (claim is not null)
            {
                _claimsAnswered.AddOrUpdate(claim.Node, 1, (_, n) => n + 1);
            }
        }
    }

    public async Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        try
        {
            if (RenewFailure is { } failure)
            {
                throw failure;
            }

            var renewed = await inner.RenewLeaseAsync(jobId, leaseToken, leaseDuration, ct);
            OnRenew?.Invoke(jobId, renewed);
            if (HoldRenewal is { } hold)
            {
                await hold.WaitAsync(ct);
            }

            return renewed;
        }
        finally
        {
            Interlocked.Increment(ref _renewCalls);
        }
    }

    public async Task<bool> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        try
        {
            OnCompletion?.Invoke(jobId);
            OnCompletionParameters?.Invoke(parameters);
            if (CompletionFailure is { } failure)
            {
                throw failure;
            }

            return await CallAsync(
                () => inner.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, ct),
                marked => OnCompleted?.Invoke(jobId, marked));
        }
        finally
        {
            Interlocked.Increment(ref _completionCalls);
        }
    }

    public async Task<bool> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        try
        {
            OnFailure?.Invoke(jobId, retryDelay, reason);
            OnFailureParameters?.Invoke(parameters);
            if (FailureWriteFailure is { } thrown)
            {
                throw thrown;
            }

            return await CallAsync(
                () => inner.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, parameters, ct),
                marked => OnFailed?.Invoke(jobId, marked));
        }
        finally
        {
            Interlocked.Increment(ref _failureCalls);
        }
    }

    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        ReadFailure is { } failure ? Task.FromException<IReadOnlyList<JobTransition>?>(failure) : inner.GetJobHistoryAsync(jobId, ct);

    /// <summary>Thrown by the calls that set and read pauses and limits, after the inner store has answered.</summary>
    public Exception? ControlFailure { get; set; }

    /// <summary>
    /// When set, claims, completions and the calls that set pauses and limits run under this lock together with their
    /// hooks, so a hook sees the store as that call left it. Only for an inner store that answers synchronously.
    /// </summary>
    public object? Linearize { get; init; }

    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) =>
        AfterControlAsync(CallAsync(() => inner.SetQueuePausedAsync(queue, paused, ct), null));

    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
        AfterControlAsync(CallAsync(() => inner.SetQueueConcurrencyLimitAsync(queue, limit, ct), null));

    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) =>
        AfterControlAsync(CallAsync(() => inner.SetMaintenanceAsync(maintenanceOn, ct), null));

    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) => AfterControlAsync(inner.GetProcessingControlsAsync(ct));

    public async Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        try
        {
            if (HeartbeatFailure is { } failure)
            {
                throw failure;
            }

            await inner.RecordHeartbeatAsync(heartbeat, ct);
        }
        finally
        {
            Interlocked.Increment(ref _heartbeatCalls);
        }
    }

    public async Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct)
    {
        try
        {
            if (ReturnFailure is { } failure)
            {
                throw failure;
            }

            return await inner.ReturnUnroutableJobsAsync(heartbeat, maxCount, ct);
        }
        finally
        {
            Interlocked.Increment(ref _returnCalls);
        }
    }

    public async Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct)
    {
        try
        {
            if (HoldSweep is { } hold)
            {
                await hold.WaitAsync(ct);
            }

            if (SweepFailure is { } failure)
            {
                throw failure;
            }

            var marked = await inner.MarkUnroutableJobsAsync(unroutableAfter, nodeLostAfter, maxCount, node, ct);
            if (SweepAnswerLost is { } lost)
            {
                throw lost;
            }

            return marked;
        }
        finally
        {
            Interlocked.Increment(ref _sweepCalls);
        }
    }

    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => inner.GetNodesAsync(ct);

    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.AddAsync(jobId, index, value, ct);

    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.RemoveAsync(jobId, index, value, ct);

    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        inner.QueryAsync(index, value, page, ct);

    public Task<long> CountAsync(string index, string value, CancellationToken ct) => inner.CountAsync(index, value, ct);

    private ClaimedJob? Corrupt(ClaimedJob? claimed)
    {
        if (claimed is null || (CorruptTraceParent is null && CorruptParameters is null && CorruptRetryDelays is null))
        {
            return claimed;
        }

        var job = claimed.Job;
        return new ClaimedJob(
            new JobInfo
            {
                Id = job.Id,
                Name = job.Name,
                State = job.State,
                Queue = job.Queue,
                Priority = job.Priority,
                Payload = job.Payload,
                CreatedAt = job.CreatedAt,
                ScheduledAt = job.ScheduledAt,
                RetryAt = job.RetryAt,
                Attempt = job.Attempt,
                MaxAttempts = job.MaxAttempts,
                RetryDelays = CorruptRetryDelays ?? job.RetryDelays,
                LeaseOwner = job.LeaseOwner,
                LeaseExpiresAt = job.LeaseExpiresAt,
                ParentId = job.ParentId,
                TraceParent = CorruptTraceParent ?? job.TraceParent,
                TraceState = job.TraceState,
                Parameters = CorruptParameters is { } corrupt ? corrupt(job.Parameters)! : job.Parameters,
            },
            claimed.LeaseToken);
    }

    private async Task<T> CallAsync<T>(Func<Task<T>> call, Action<T>? answered)
    {
        if (Linearize is { } gate)
        {
            lock (gate)
            {
                var task = call();
                if (!task.IsCompleted)
                {
                    throw new InvalidOperationException("Linearize needs an inner store that answers synchronously.");
                }

                var result = task.GetAwaiter().GetResult();
                answered?.Invoke(result);
                return result;
            }
        }

        var answer = await call();
        answered?.Invoke(answer);
        return answer;
    }

    private async Task<T> AfterControlAsync<T>(Task<T> call)
    {
        var result = await call;
        return ControlFailure is { } failure ? throw failure : result;
    }
}

/// <summary>A database transaction that is never used, only passed.</summary>
internal sealed class UnusedTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    public override void Commit() => throw new InvalidOperationException("The transaction is only passed, never used.");

    public override void Rollback() => throw new InvalidOperationException("The transaction is only passed, never used.");
}

internal static class Payloads
{
    /// <summary>The overhead of a BlobJob's payload: <c>{"Data":""}</c>.</summary>
    private const int BlobOverhead = 11;

    /// <summary>A BlobJob whose payload, as the default serializer writes it, is exactly <paramref name="bytes"/> UTF-8 bytes.</summary>
    public static BlobJob Blob(long bytes) => new(new string('x', checked((int)(bytes - BlobOverhead))));

    /// <summary>The id the in-memory store gives its <paramref name="n"/>th job, so a test can tell how many it stored.</summary>
    public static JobId NthId(long n) => new(n.ToString("D19", System.Globalization.CultureInfo.InvariantCulture));
}
