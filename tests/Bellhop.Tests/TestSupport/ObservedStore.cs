using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Passes every call to a store and counts the ones a test watches. A test can make the job calls fail, hold creation or
/// the job reads until it lets them go, change what the job reads return, or report other capabilities.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The store it wraps is owned by the test.")]
internal sealed class ObservedStore(IJobStore inner) : IJobStore
{
    private readonly ConcurrentDictionary<string, int> _claimsAnswered = new(StringComparer.Ordinal);
    private int _promoteCalls;
    private int _queueDepthCalls;
    private int _capabilityReads;
    private int _claimCalls;
    private int _renewCalls;
    private int _completionCalls;
    private int _heartbeatCalls;
    private int _sweepCalls;
    private int _returnCalls;
    private int _failureCalls;
    private int _recoverCalls;
    private int _releaseCalls;
    private int _heldClockReads;
    private int _heldOutcomes;
    private int _heldReleases;
    private int _heldClaims;
    private int _heldLaunchRecords;
    private int _recurringReads;
    private int _failingRecurringReads;
    private Exception? _nextRecurringReadFailure;
    private int _dueReads;
    private int _schemaReads;
    private int _migrateCalls;
    private int _cancellationReads;
    private int _waitingStartCalls;
    private int _cleanupCalls;
    private int _batchCleanupCalls;
    private int _workWaits;
    private int _jobCountReads;
    private int _nodeReads;
    private int _jobReads;
    private int _apiKeyLookups;
    private int _readsHeldNow;
    private int _notificationLeaseCalls;
    private int _dueDeliveryReads;
    private int _digestPasses;
    private int _stopRecords;
    private int _bulkCreateCalls;
    private int _resultReads;
    private int _sampleWrites;
    private int _sampleReads;
    private int _sampleRemovals;
    private Exception? _sampleWriteFailure;
    private Exception? _schemaFailure;

    public IJobStore Inner => inner;

    public int PromoteCalls => Volatile.Read(ref _promoteCalls);

    /// <summary>The queue-depth reads that reached this store.</summary>
    public int QueueDepthCalls => Volatile.Read(ref _queueDepthCalls);

    /// <summary>When set, every queue-depth read throws it.</summary>
    public Exception? QueueDepthFailure { get; set; }

    public int CapabilityReads => Volatile.Read(ref _capabilityReads);

    public int ClaimCalls => Volatile.Read(ref _claimCalls);

    /// <summary>The claim calls of <paramref name="node"/> that have answered or thrown.</summary>
    public int ClaimsAnsweredBy(string node) => _claimsAnswered.GetValueOrDefault(node);

    public int RenewCalls => Volatile.Read(ref _renewCalls);

    public int CompletionCalls => Volatile.Read(ref _completionCalls);

    public int HeartbeatCalls => Volatile.Read(ref _heartbeatCalls);

    public int SweepCalls => Volatile.Read(ref _sweepCalls);

    public int ReturnCalls => Volatile.Read(ref _returnCalls);

    /// <summary>The lease recovery calls that have answered or thrown.</summary>
    public int RecoverCalls => Volatile.Read(ref _recoverCalls);

    /// <summary>The shutdown release calls that have answered or thrown.</summary>
    public int ReleaseCalls => Volatile.Read(ref _releaseCalls);

    /// <summary>Thrown by ReleaseJobAsync instead of releasing the job.</summary>
    public Exception? ReleaseFailure { get; set; }

    /// <summary>
    /// Awaited by ReleaseJobAsync, without the call's token, before the inner store releases the job, as by a store
    /// whose connection hangs.
    /// </summary>
    public Task? HoldRelease { get; set; }

    /// <summary>How many releases have started waiting on <see cref="HoldRelease"/>.</summary>
    public int HeldReleases => Volatile.Read(ref _heldReleases);

    /// <summary>Thrown by RecoverExpiredLeasesAsync instead of recovering jobs.</summary>
    public Exception? RecoveryFailure { get; set; }

    /// <summary>
    /// Awaited by RecoverExpiredLeasesAsync after the inner store has moved the jobs and before it answers, as when the
    /// answer is slow to come back; the call's token cancels the wait.
    /// </summary>
    public Task? HoldRecoveryAnswer { get; set; }

    /// <summary>Thrown by RecordHeartbeatAsync instead of recording the heartbeat.</summary>
    public Exception? HeartbeatFailure { get; set; }

    /// <summary>How many times GetRecurringJobsAsync or GetRecurringJobAsync was called, failed or not.</summary>
    public int RecurringReads => Volatile.Read(ref _recurringReads);

    /// <summary>Thrown by GetRecurringJobsAsync and GetRecurringJobAsync instead of reading the recurring jobs.</summary>
    public Exception? RecurringReadFailure { get; set; }

    /// <summary>How many of the reads <see cref="FailNextRecurringReads"/> armed are still to fail.</summary>
    public int FailingRecurringReads => Volatile.Read(ref _failingRecurringReads);

    /// <summary>Makes the next <paramref name="count"/> calls of GetRecurringJobsAsync throw <paramref name="failure"/>; later ones read again.</summary>
    public void FailNextRecurringReads(Exception failure, int count = 1)
    {
        Volatile.Write(ref _nextRecurringReadFailure, failure);
        Volatile.Write(ref _failingRecurringReads, count);
    }

    /// <summary>
    /// Awaited with the job's name before each recurring add or write reaches the inner store, so a test can land
    /// another write between a caller's read and its write.
    /// </summary>
    public Func<string, Task>? BeforeRecurringWrite { get; set; }

    /// <summary>Thrown by WriteRecurringJobAsync instead of writing, as by a store that cannot be reached.</summary>
    public Exception? RecurringWriteFailure { get; set; }

    /// <summary>Thrown by WriteRecurringJobAsync after the inner store wrote, as by a store whose answer was lost.</summary>
    public Exception? RecurringWriteAnswerLost { get; set; }

    /// <summary>What WriteRecurringJobAsync answers instead of the inner store's, as from a broken store.</summary>
    public Func<RecurringJobWriteResult?, RecurringJobWriteResult?>? CorruptRecurringWrite { get; set; }

    /// <summary>Thrown by GetDueRecurringJobsAsync instead of reading the due jobs.</summary>
    public Exception? DueReadFailure { get; set; }

    /// <summary>The GetDueRecurringJobsAsync calls that have answered or thrown.</summary>
    public int DueReads => Volatile.Read(ref _dueReads);

    /// <summary>The recurring writes that reached the inner store, each with whether it landed, in order.</summary>
    public ConcurrentQueue<(RecurringJobWrite Write, bool Landed)> RecurringWrites { get; } = new();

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

    /// <summary>
    /// Awaited by ClaimJobAsync, without the call's token, before the inner store claims, and the claim is then made
    /// without the token either, as by a store that does not honour cancellation.
    /// </summary>
    public Task? HoldClaim { get; set; }

    /// <summary>How many claims have started waiting on <see cref="HoldClaim"/>.</summary>
    public int HeldClaims => Volatile.Read(ref _heldClaims);

    /// <summary>Thrown by RenewLeaseAsync instead of renewing.</summary>
    public Exception? RenewFailure { get; set; }

    /// <summary>Thrown by MarkJobSucceededAsync and MarkJobSucceededWithResultAsync instead of marking the job.</summary>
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

    /// <summary>The timeout claimed jobs are handed out with instead of their own, as from a store another writer corrupted.</summary>
    public TimeSpan? CorruptTimeout { get; init; }

    /// <summary>Called with each claim's result, once the inner store has answered.</summary>
    public Action<ClaimedJob?>? OnClaim { get; set; }

    /// <summary>Called with each renewal's job and result, once the inner store has answered.</summary>
    public Action<JobId, DateTimeOffset?>? OnRenew { get; set; }

    /// <summary>
    /// Awaited by RenewLeaseAsync once the inner store has renewed, with the call's token, so a renewal can be cancelled
    /// after it made its change.
    /// </summary>
    public Task? HoldRenewal { get; set; }

    /// <summary>
    /// Awaited by both success writes and MarkJobFailedAsync, without the call's token, before the inner store marks the
    /// job, as by a store slow to answer.
    /// </summary>
    public Task? HoldOutcome { get; set; }

    /// <summary>How many success and failure writes have started waiting on <see cref="HoldOutcome"/>.</summary>
    public int HeldOutcomes => Volatile.Read(ref _heldOutcomes);

    /// <summary>Called on each completion, before the inner store marks the job.</summary>
    public Action<JobId>? OnCompletion { get; set; }

    /// <summary>Called with the parameters of each completion, before the inner store marks the job.</summary>
    public Action<IReadOnlyDictionary<string, string>?>? OnCompletionParameters { get; set; }

    /// <summary>Called with each completion's job and result, once the inner store has answered.</summary>
    public Action<JobId, bool>? OnCompleted { get; set; }

    /// <summary>The capabilities to report instead of the inner store's.</summary>
    public StoreCapabilities? Capabilities { get; init; }

    /// <summary>The job of every CreateJobAsync call that reached this store, in order.</summary>
    public ConcurrentQueue<NewJob> Creates { get; } = new();

    /// <summary>The job and transaction of every CreateJobInTransactionAsync call that reached this store, in order.</summary>
    public ConcurrentQueue<(NewJob Job, DbTransaction Transaction)> TransactionalCreates { get; } = new();

    /// <summary>
    /// True makes CreateJobInTransactionAsync store the job with the inner store's CreateJobAsync, as a store with
    /// transactional enqueue would once the application commits; false passes the call on to the inner store.
    /// </summary>
    public bool CreatesInTransactionThroughInner { get; init; }

    /// <summary>Thrown by CreateJobAsync, CreateJobInTransactionAsync, CreateContinuationAsync, CreateChainAsync and CreateBatchAsync instead of storing anything.</summary>
    public Exception? CreateFailure { get; set; }

    /// <summary>Thrown by GetJobAsync, GetJobHistoryAsync and QueryJobsAsync.</summary>
    public Exception? ReadFailure { get; set; }

    /// <summary>The GetJobAsync, GetJobHistoryAsync and QueryJobsAsync calls that reached this store, failed ones included.</summary>
    public int JobReads => Volatile.Read(ref _jobReads);

    /// <summary>
    /// Awaited by GetJobAsync, GetJobHistoryAsync and QueryJobsAsync before they read, until it completes or the call is
    /// cancelled.
    /// </summary>
    public Task? HoldReads { get; set; }

    /// <summary>The reads waiting on <see cref="HoldReads"/> now; one its call cancelled, or that went on, no longer counts.</summary>
    public int ReadsHeldNow => Volatile.Read(ref _readsHeldNow);

    /// <summary>Replaces each job GetJobAsync reads, as a store holding a value this version has no name for would.</summary>
    public Func<JobInfo, JobInfo>? ChangeJob { get; set; }

    /// <summary>Replaces each history GetJobHistoryAsync reads.</summary>
    public Func<IReadOnlyList<JobTransition>, IReadOnlyList<JobTransition>>? ChangeHistory { get; set; }

    /// <summary>Replaces each page QueryJobsAsync reads.</summary>
    public Func<IReadOnlyList<JobSummary>, IReadOnlyList<JobSummary>>? ChangeSummaries { get; set; }

    /// <summary>Replaces each list GetLaunchesAsync reads, as a store holding a launch of a newer version would.</summary>
    public Func<IReadOnlyList<LaunchInfo>, IReadOnlyList<LaunchInfo>>? ChangeLaunches { get; set; }

    /// <summary>Thrown by PromoteDueJobsAsync instead of promoting.</summary>
    public Exception? PromoteFailure { get; set; }

    /// <summary>Awaited by CreateJobAsync, CreateJobInTransactionAsync, CreateContinuationAsync, CreateChainAsync and CreateBatchAsync before they store anything.</summary>
    public Task? HoldCreation { get; set; }

    /// <summary>Thrown by RecordLaunchAsync instead of recording the launch.</summary>
    public Exception? LaunchFailure { get; set; }

    /// <summary>Awaited by RecordLaunchAsync before the inner store records the launch; the call's token cancels the wait.</summary>
    public Task? HoldLaunchRecord { get; set; }

    /// <summary>How many launch records have started waiting on <see cref="HoldLaunchRecord"/>.</summary>
    public int HeldLaunchRecords => Volatile.Read(ref _heldLaunchRecords);

    /// <summary>Replaces the inner store's answer to CreateJobAsync, as a store that breaks the contract would.</summary>
    public Func<JobCreation, JobCreation>? ChangeCreation { get; set; }

    /// <summary>The GetJobResultAsync calls that reached this store, failed ones included.</summary>
    public int ResultReads => Volatile.Read(ref _resultReads);

    /// <summary>Thrown by GetJobResultAsync instead of reading the result.</summary>
    public Exception? ResultReadFailure { get; set; }

    /// <summary>The CreateJobsAsync calls that reached this store, failed ones included.</summary>
    public int BulkCreateCalls => Volatile.Read(ref _bulkCreateCalls);

    /// <summary>Thrown by CreateJobsAsync instead of storing the jobs, as by a store that cannot be reached.</summary>
    public Exception? BulkCreateFailure { get; set; }

    /// <summary>Thrown by CreateJobsAsync after the inner store stored the jobs, as by a store whose answer was lost.</summary>
    public Exception? BulkCreateAnswerLost { get; set; }

    /// <summary>Awaited by CreateJobsAsync, with the call's token, before it stores the jobs.</summary>
    public Task? HoldBulkCreation { get; set; }

    /// <summary>Replaces the inner store's answer to CreateJobsAsync, as a store that breaks the contract would.</summary>
    public Func<IReadOnlyList<JobCreation>, IReadOnlyList<JobCreation>?>? ChangeBulkCreations { get; set; }

    /// <summary>Called on each promotion, before the inner store promotes.</summary>
    public Action? OnPromote { get; set; }

    /// <summary>Called with the inner store's answer to each promotion that it answered.</summary>
    public Action<JobPromotion>? OnPromoted { get; set; }

    /// <summary>Replaces the inner store's answer to PromoteDueJobsAsync, as a store that breaks the contract would.</summary>
    public Func<JobPromotion, JobPromotion?>? ChangePromotion { get; set; }

    /// <summary>The look-ahead of every promotion that reached this store, in call order.</summary>
    public ConcurrentQueue<TimeSpan> PromoteLookAheads { get; } = new();

    /// <summary>
    /// Makes every call a worker makes in the background fail with <paramref name="failure"/>, as for a node cut off from
    /// the store or crashed while its handlers run; null lets them through again.
    /// </summary>
    public void CutOff(Exception? failure)
    {
        ClaimFailure = failure;
        RenewFailure = failure;
        CompletionFailure = failure;
        FailureWriteFailure = failure;
        HeartbeatFailure = failure;
        ReturnFailure = failure;
        SweepFailure = failure;
        PromoteFailure = failure;
        RecoveryFailure = failure;
        CancellationReadFailure = failure;
        DetachmentRecordFailure = failure;
    }

    /// <summary>Thrown by GetUtcNowAsync instead of reading the store's clock, as by a store that cannot be reached.</summary>
    public Exception? ClockFailure { get; set; }

    /// <summary>Awaited by GetUtcNowAsync, with the call's token, before it reads the store's clock.</summary>
    public Task? HoldClock { get; set; }

    /// <summary>How many GetUtcNowAsync calls have started waiting on <see cref="HoldClock"/>.</summary>
    public int HeldClockReads => Volatile.Read(ref _heldClockReads);

    /// <summary>The schema state to report instead of the inner store's, as when another node migrated the store.</summary>
    public StoreSchema? Schema { get; set; }

    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        if (HoldClock is { } hold)
        {
            Interlocked.Increment(ref _heldClockReads);
            await hold.WaitAsync(ct);
        }

        return ClockFailure is { } failure ? throw failure : await inner.GetUtcNowAsync(ct);
    }

    /// <summary>Thrown by GetSchemaAsync, as by a store that cannot be reached; null lets it through again.</summary>
    public Exception? SchemaFailure
    {
        get => Volatile.Read(ref _schemaFailure);
        set => Volatile.Write(ref _schemaFailure, value);
    }

    /// <summary>The GetSchemaAsync calls so far, failed ones included.</summary>
    public int SchemaReads => Volatile.Read(ref _schemaReads);

    /// <summary>The MigrateAsync calls so far.</summary>
    public int MigrateCalls => Volatile.Read(ref _migrateCalls);

    /// <summary>
    /// The schema this store shares with other nodes' stores, read and migrated under its lock instead of the inner
    /// store's.
    /// </summary>
    public SharedSchema? SharedSchema { get; init; }

    public async Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _schemaReads);
        if (SchemaFailure is { } failure)
        {
            throw failure;
        }

        return Schema ?? SharedSchema?.Read() ?? await inner.GetSchemaAsync(ct);
    }

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _migrateCalls);
        return SharedSchema is { } shared ? shared.MigrateAsync(this, ct) : inner.MigrateAsync(ct);
    }

    public async Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _capabilityReads);
        return Capabilities ?? await inner.GetCapabilitiesAsync(ct);
    }

    public async Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        Creates.Enqueue(job);
        if (HoldCreation is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        var creation = await inner.CreateJobAsync(job, node, ct);
        return ChangeCreation is { } change ? change(creation) : creation;
    }

    // The same holds, failures and changes as an ordinary create.
    public async Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        TransactionalCreates.Enqueue((job, transaction));
        if (HoldCreation is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        var creation = CreatesInTransactionThroughInner
            ? await inner.CreateJobAsync(job, node, ct)
            : await inner.CreateJobInTransactionAsync(job, transaction, node, ct);
        return ChangeCreation is { } change ? change(creation) : creation;
    }

    public async Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct)
    {
        await BeforeCreatingAsync(ct);
        return await inner.CreateContinuationAsync(job, condition, node, ct);
    }

    public async Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
    {
        await BeforeCreatingAsync(ct);
        return await inner.CreateChainAsync(steps, node, ct);
    }

    /// <summary>Replaces the inner store's answer to CreateBatchAsync, as a store that breaks the contract would.</summary>
    public Func<BatchCreation, BatchCreation>? ChangeBatchCreation { get; set; }

    public async Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        await BeforeCreatingAsync(ct);
        var creation = await inner.CreateBatchAsync(batch, node, ct);
        return ChangeBatchCreation is { } change ? change(creation) : creation;
    }

    /// <summary>Thrown by GetBatchAsync instead of reading the batch.</summary>
    public Exception? BatchReadFailure { get; set; }

    /// <summary>
    /// Replaces each answer GetBatchAsync reads, null included, as a store that removed the batch or holds a state this
    /// version has no name for would; given the batch id asked for.
    /// </summary>
    public Func<string, BatchInfo?, BatchInfo?>? ChangeBatch { get; set; }

    public async Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct)
    {
        if (BatchReadFailure is { } failure)
        {
            throw failure;
        }

        var batch = await inner.GetBatchAsync(batchId, ct);
        return ChangeBatch is { } change ? change(batchId, batch) : batch;
    }

    /// <summary>The RemoveExpiredBatchesAsync calls that have answered or thrown.</summary>
    public int BatchCleanupCalls => Volatile.Read(ref _batchCleanupCalls);

    /// <summary>Called before each RemoveExpiredBatchesAsync reaches the inner store, with the max count it was given.</summary>
    public Action<int>? BeforeBatchCleanup { get; set; }

    /// <summary>What each RemoveExpiredBatchesAsync call that answered removed, in order.</summary>
    public ConcurrentQueue<IReadOnlyList<BatchRemoval>> BatchCleanups { get; } = new();

    public async Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        try
        {
            BeforeBatchCleanup?.Invoke(maxCount);
            var removals = await inner.RemoveExpiredBatchesAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);
            BatchCleanups.Enqueue(removals);
            return removals;
        }
        finally
        {
            Interlocked.Increment(ref _batchCleanupCalls);
        }
    }

    private async Task BeforeCreatingAsync(CancellationToken ct)
    {
        if (HoldCreation is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (CreateFailure is { } failure)
        {
            throw failure;
        }
    }

    public async Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        Interlocked.Increment(ref _jobReads);
        await HoldReadAsync(ct);
        if (ReadFailure is { } failure)
        {
            throw failure;
        }

        var job = await inner.GetJobAsync(jobId, ct);
        return job is not null && ChangeJob is { } change ? change(job) : job;
    }

    public async Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        try
        {
            PromoteLookAheads.Enqueue(lookAhead);
            OnPromote?.Invoke();
            if (PromoteFailure is { } failure)
            {
                throw failure;
            }

            var promotion = await inner.PromoteDueJobsAsync(maxCount, lookAhead, node, ct);
            OnPromoted?.Invoke(promotion);
            return ChangePromotion is { } change ? change(promotion)! : promotion;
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

            if (HoldClaim is { } hold)
            {
                Interlocked.Increment(ref _heldClaims);
                await hold;
                ct = CancellationToken.None;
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

    public Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        SucceedAsync(jobId, parameters, () => inner.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, ct));

    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct) =>
        SucceedAsync(jobId, parameters, () => inner.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, parameters, result, ct));

    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct)
    {
        Interlocked.Increment(ref _resultReads);
        return ResultReadFailure is { } failure ? throw failure : inner.GetJobResultAsync(jobId, ct);
    }

    // Both success writes, with or without a result, pass the same hooks.
    private async Task<ResolvedContinuations?> SucceedAsync(
        JobId jobId, IReadOnlyDictionary<string, string>? parameters, Func<Task<ResolvedContinuations?>> succeed)
    {
        try
        {
            OnCompletion?.Invoke(jobId);
            OnCompletionParameters?.Invoke(parameters);
            await HeldOutcomeAsync();
            if (CompletionFailure is { } failure)
            {
                throw failure;
            }

            return await CallAsync(succeed, marked => OnCompleted?.Invoke(jobId, marked is not null));
        }
        finally
        {
            Interlocked.Increment(ref _completionCalls);
        }
    }

    public async Task<ResolvedContinuations?> MarkJobFailedAsync(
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
            await HeldOutcomeAsync();
            if (FailureWriteFailure is { } thrown)
            {
                throw thrown;
            }

            return await CallAsync(
                () => inner.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, parameters, ct),
                marked => OnFailed?.Invoke(jobId, marked is not null));
        }
        finally
        {
            Interlocked.Increment(ref _failureCalls);
        }
    }

    public async Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        Interlocked.Increment(ref _jobReads);
        await HoldReadAsync(ct);
        if (ReadFailure is { } failure)
        {
            throw failure;
        }

        var history = await inner.GetJobHistoryAsync(jobId, ct);
        return history is not null && ChangeHistory is { } change ? change(history) : history;
    }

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

    public async Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        try
        {
            if (RecoveryFailure is { } failure)
            {
                throw failure;
            }

            var recovered = await inner.RecoverExpiredLeasesAsync(maxCount, node, ct);
            if (HoldRecoveryAnswer is { } hold)
            {
                await hold.WaitAsync(ct);
            }

            return recovered;
        }
        finally
        {
            Interlocked.Increment(ref _recoverCalls);
        }
    }

    public async Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct)
    {
        try
        {
            if (HoldRelease is { } hold)
            {
                Interlocked.Increment(ref _heldReleases);
                await hold;
            }

            if (ReleaseFailure is { } failure)
            {
                throw failure;
            }

            return await inner.ReleaseJobAsync(jobId, leaseToken, node, ct);
        }
        finally
        {
            Interlocked.Increment(ref _releaseCalls);
        }
    }

    /// <summary>Thrown by CancelJobAsync instead of cancelling the job.</summary>
    public Exception? CancelFailure { get; set; }

    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
        CancelFailure is { } failure ? Task.FromException<JobCancellation?>(failure) : inner.CancelJobAsync(jobId, node, ct);

    /// <summary>Thrown by GetCancellationRequestsAsync instead of reading the requests.</summary>
    public Exception? CancellationReadFailure { get; set; }

    /// <summary>The GetCancellationRequestsAsync calls so far, failed ones included.</summary>
    public int CancellationReads => Volatile.Read(ref _cancellationReads);

    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        Interlocked.Increment(ref _cancellationReads);
        return CancellationReadFailure is { } failure
            ? Task.FromException<IReadOnlyList<JobId>>(failure)
            : inner.GetCancellationRequestsAsync(node, ct);
    }

    public async Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        await HeldOutcomeAsync();
        if (CompletionFailure is { } thrown)
        {
            throw thrown;
        }

        return await inner.MarkJobCancelledAsync(jobId, leaseToken, node, failure, parameters, ct);
    }

    /// <summary>Thrown by RecordDetachmentAsync instead of recording the handler.</summary>
    public Exception? DetachmentRecordFailure { get; set; }

    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
        DetachmentRecordFailure is { } failure
            ? Task.FromException<bool>(failure)
            : inner.RecordDetachmentAsync(jobId, leaseToken, detachment, ct);

    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
        inner.AddJobTagAsync(jobId, leaseToken, tag, ct);

    /// <summary>Every AppendJobLogAsync call that reached this store, in order, failed or held ones included.</summary>
    public ConcurrentQueue<(JobId JobId, JobLogAppend Append)> LogAppends { get; } = new();

    /// <summary>What each AppendJobLogAsync call answered, in the order they ended; a null outcome for one that threw.</summary>
    public ConcurrentQueue<(JobId JobId, JobLogAppendOutcome? Outcome)> LogAppendAnswers { get; } = new();

    /// <summary>
    /// Awaited with each log append before the inner store stores it, so a test can hold the write, or fail it by throwing,
    /// as a slow or broken store would.
    /// </summary>
    public Func<JobId, JobLogAppend, Task>? BeforeAppend { get; set; }

    public async Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct)
    {
        LogAppends.Enqueue((jobId, append));
        JobLogAppendOutcome? outcome = null;
        try
        {
            if (BeforeAppend is { } before)
            {
                await before(jobId, append);
            }

            outcome = await inner.AppendJobLogAsync(jobId, leaseToken, append, ct);
            return outcome.Value;
        }
        finally
        {
            LogAppendAnswers.Enqueue((jobId, outcome));
        }
    }

    /// <summary>Thrown by GetJobLogAsync instead of reading the log.</summary>
    public Exception? LogReadFailure { get; set; }

    /// <summary>
    /// Replaces each answer GetJobLogAsync reads, null included, as a store that lost the job between reads or holds a
    /// value this version has no name for would.
    /// </summary>
    public Func<JobLog?, JobLog?>? ChangeLog { get; set; }

    public async Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct)
    {
        if (LogReadFailure is { } failure)
        {
            throw failure;
        }

        var log = await inner.GetJobLogAsync(jobId, ct);
        return ChangeLog is { } change ? change(log) : log;
    }

    /// <summary>The fraction and message of every SetJobProgressAsync call that reached this store, in order, failed or held ones included.</summary>
    public ConcurrentQueue<(double Fraction, string? Message)> ProgressWrites { get; } = new();

    /// <summary>
    /// Awaited with each progress report and the call's token before the inner store stores it, so a test can hold the
    /// write, or fail it by throwing, as a slow or broken store would.
    /// </summary>
    public Func<double, string?, CancellationToken, Task>? BeforeProgress { get; set; }

    public async Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct)
    {
        ProgressWrites.Enqueue((fraction, message));
        if (BeforeProgress is { } before)
        {
            await before(fraction, message, ct);
        }

        return await inner.SetJobProgressAsync(jobId, leaseToken, fraction, message, ct);
    }

    /// <summary>Thrown by RequeueJobAsync instead of requeuing the job.</summary>
    public Exception? RequeueFailure { get; set; }

    /// <summary>
    /// Called with each requeue's job before the inner store requeues it, so a test can change the job meanwhile or fail
    /// the call part-way through a bulk requeue by throwing.
    /// </summary>
    public Action<JobId>? BeforeRequeue { get; set; }

    /// <summary>Thrown by QueryDeadLetteredJobsAsync instead of reading the page.</summary>
    public Exception? DeadLetterQueryFailure { get; set; }

    /// <summary>The page QueryDeadLetteredJobsAsync answers instead of the inner store's, as from a broken store.</summary>
    public Func<IReadOnlyList<JobId>, IReadOnlyList<JobId>>? CorruptDeadLetterPage { get; set; }

    /// <summary>The pages QueryDeadLetteredJobsAsync was asked for, in order.</summary>
    public ConcurrentQueue<JobIndexPage> DeadLetterPages { get; } = new();

    /// <summary>Thrown by DeleteJobAsync instead of deleting the job.</summary>
    public Exception? DeleteFailure { get; set; }

    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
    {
        BeforeRequeue?.Invoke(jobId);
        return RequeueFailure is { } failure
            ? Task.FromException<JobRequeue?>(failure)
            : inner.RequeueJobAsync(jobId, node, requiredState, ct);
    }

    public async Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        DeadLetterPages.Enqueue(page);
        if (DeadLetterQueryFailure is { } failure)
        {
            throw failure;
        }

        var ids = await inner.QueryDeadLetteredJobsAsync(query, page, ct);
        return CorruptDeadLetterPage is { } corrupt ? corrupt(ids) : ids;
    }

    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
        DeleteFailure is { } failure ? Task.FromException<JobDeletion?>(failure) : inner.DeleteJobAsync(jobId, node, ct);

    /// <summary>The node-record reads that reached this store.</summary>
    public int NodeReads => Volatile.Read(ref _nodeReads);

    /// <summary>
    /// Replaces each list GetNodesAsync reads, as a store shared with nodes this store's calls cannot write would, such as
    /// a node of an earlier release that records no namespace.
    /// </summary>
    public Func<IReadOnlyList<NodeRecord>, IReadOnlyList<NodeRecord>>? ChangeNodes { get; set; }

    public async Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _nodeReads);
        var nodes = await inner.GetNodesAsync(ct);
        return ChangeNodes is { } change ? change(nodes) : nodes;
    }

    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => inner.GetSchedulingLagAsync(ct);

    private Exception? TakeArmedReadFailure()
    {
        while (true)
        {
            var left = Volatile.Read(ref _failingRecurringReads);
            if (left <= 0)
            {
                return null;
            }

            if (Interlocked.CompareExchange(ref _failingRecurringReads, left - 1, left) == left)
            {
                return Volatile.Read(ref _nextRecurringReadFailure);
            }
        }
    }

    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        try
        {
            if (RecurringReadFailure is { } failure)
            {
                throw failure;
            }

            if (TakeArmedReadFailure() is { } armed)
            {
                throw armed;
            }

            return await inner.GetRecurringJobsAsync(ct);
        }
        finally
        {
            Interlocked.Increment(ref _recurringReads);
        }
    }

    public async Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        if (BeforeRecurringWrite is { } before)
        {
            await before(job.Name);
        }

        return await inner.AddRecurringJobAsync(job, ct);
    }

    /// <summary>Thrown by CreateOccurrenceAsync instead of creating the occurrence.</summary>
    public Exception? OccurrenceFailure { get; set; }

    /// <summary>Thrown by StartWaitingOccurrencesAsync instead of starting occurrences.</summary>
    public Exception? WaitingStartFailure { get; set; }

    /// <summary>The StartWaitingOccurrencesAsync calls that have answered or thrown.</summary>
    public int WaitingStartCalls => Volatile.Read(ref _waitingStartCalls);

    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        OccurrenceFailure is { } failure ? Task.FromException<OccurrenceDecision>(failure) : inner.CreateOccurrenceAsync(occurrence, node, ct);

    public async Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        try
        {
            if (WaitingStartFailure is { } failure)
            {
                throw failure;
            }

            return await inner.StartWaitingOccurrencesAsync(maxCount, node, ct);
        }
        finally
        {
            Interlocked.Increment(ref _waitingStartCalls);
        }
    }

    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
        inner.GetOccurrencesAsync(recurringJobName, ct);

    public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
        inner.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);

    /// <summary>The RemoveExpiredJobsAsync calls that have answered or thrown.</summary>
    public int CleanupCalls => Volatile.Read(ref _cleanupCalls);

    /// <summary>
    /// Called before each RemoveExpiredJobsAsync reaches the inner store, so a test can note the time, change jobs
    /// meanwhile, or fail the call by throwing.
    /// </summary>
    public Action? BeforeCleanup { get; set; }

    /// <summary>The list RemoveExpiredJobsAsync answers instead of the inner store's, as from a broken store.</summary>
    public Func<IReadOnlyList<JobInfo>, IReadOnlyList<JobInfo>>? CorruptCleanupBatch { get; set; }

    /// <summary>What each RemoveExpiredJobsAsync call that answered removed, in order.</summary>
    public ConcurrentQueue<IReadOnlyList<JobInfo>> CleanupBatches { get; } = new();

    public async Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        try
        {
            BeforeCleanup?.Invoke();
            var removal = await inner.RemoveExpiredJobsAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);
            CleanupBatches.Enqueue(removal.Jobs);
            return CorruptCleanupBatch is { } corrupt ? new JobRemoval(corrupt(removal.Jobs), removal.Continuations) : removal;
        }
        finally
        {
            Interlocked.Increment(ref _cleanupCalls);
        }
    }

    /// <summary>Thrown by GetLastOutcomeAsync instead of reading the last outcome.</summary>
    public Exception? LastOutcomeFailure { get; set; }

    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
        LastOutcomeFailure is { } failure ? Task.FromException<RecurringJobOutcome?>(failure) : inner.GetLastOutcomeAsync(recurringJobName, ct);

    public async Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        try
        {
            if (DueReadFailure is { } failure)
            {
                throw failure;
            }

            return await inner.GetDueRecurringJobsAsync(maxCount, ct);
        }
        finally
        {
            Interlocked.Increment(ref _dueReads);
        }
    }

    public async Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
    {
        if (BeforeRecurringWrite is { } before)
        {
            await before(write.Read.Name);
        }

        if (RecurringWriteFailure is { } failure)
        {
            throw failure;
        }

        var result = await inner.WriteRecurringJobAsync(write, node, ct);
        RecurringWrites.Enqueue((write, result is not null));
        if (RecurringWriteAnswerLost is { } lost)
        {
            throw lost;
        }

        return CorruptRecurringWrite is { } corrupt ? corrupt(result) : result;
    }

    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
        inner.GetRecurringMissesAsync(after, maxCount, ct);

    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
        inner.RemoveExpiredRecurringMissesAsync(retention, maxCount, ct);

    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
        inner.ClaimJobByIdAsync(jobId, node, leaseDuration, ct);

    public async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _queueDepthCalls);
        if (QueueDepthFailure is { } failure)
        {
            throw failure;
        }

        return await inner.GetQueueDepthsAsync(ct);
    }

    /// <summary>The WaitForWorkAsync calls that reached this store.</summary>
    public int WorkWaits => Volatile.Read(ref _workWaits);

    /// <summary>Answers WaitForWorkAsync instead of the inner store, as a store that pushes notifications would.</summary>
    public Func<CancellationToken, Task>? WaitForWork { get; set; }

    public Task WaitForWorkAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _workWaits);
        return WaitForWork is { } wait ? wait(ct) : inner.WaitForWorkAsync(ct);
    }

    /// <summary>The job-count reads that reached this store, failed ones included.</summary>
    public int JobCountReads => Volatile.Read(ref _jobCountReads);

    /// <summary>When set, every job-count read throws it.</summary>
    public Exception? JobCountsFailure { get; set; }

    /// <summary>When set, every job-count read waits for it before it reaches the inner store.</summary>
    public Task? HoldJobCounts { get; set; }

    public async Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        Interlocked.Increment(ref _jobCountReads);
        if (HoldJobCounts is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (JobCountsFailure is { } failure)
        {
            throw failure;
        }

        return await inner.GetJobCountsAsync(window, ct);
    }

    public async Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct)
    {
        Interlocked.Increment(ref _jobReads);
        await HoldReadAsync(ct);
        if (ReadFailure is { } failure)
        {
            throw failure;
        }

        var jobs = await inner.QueryJobsAsync(query, page, ct);
        return ChangeSummaries is { } change ? change(jobs) : jobs;
    }

    /// <summary>When set, every notification lease call, publication and delivery write throws it.</summary>
    public Exception? NotificationFailure { get; set; }

    /// <summary>The notification lease takes and renewals that reached this store, failed ones included.</summary>
    public int NotificationLeaseCalls => Volatile.Read(ref _notificationLeaseCalls);

    /// <summary>When set, a lease take reaches the inner store and then throws, as a take whose answer was lost does.</summary>
    public bool LoseNotificationTakeAnswers { get; set; }

    /// <summary>When set, every publication of the rules throws it, before it reaches the inner store.</summary>
    public Exception? PublishFailure { get; set; }

    /// <summary>When set, every publication of the rules is refused, as the store refuses one whose lease has gone.</summary>
    public bool RefuseNotificationPublications { get; set; }

    /// <summary>When set, every lease release waits for it, or for its call's cancellation, before it reaches the inner store.</summary>
    public Task? HoldNotificationReleases { get; set; }

    /// <summary>
    /// When set, every notification lease take and renewal throws it while the delivery writes still go through, as for a
    /// node whose lease calls time out.
    /// </summary>
    public Exception? NotificationLeaseFailure { get; set; }

    /// <summary>The reads of the due notification deliveries that reached this store, failed ones included.</summary>
    public int DueDeliveryReads => Volatile.Read(ref _dueDeliveryReads);

    /// <summary>When set, every read of the due notification deliveries throws it.</summary>
    public Exception? DueDeliveriesFailure { get; set; }

    /// <summary>
    /// Called with each delivery update before it reaches the inner store; an exception it returns is thrown instead of
    /// writing, so a test can fail one delivery's claim or outcome write.
    /// </summary>
    public Func<NotificationDeliveryUpdate, Exception?>? FailDeliveryUpdate { get; set; }

    /// <summary>
    /// Called with each delivery update before it reaches the inner store, which it reaches once the returned task ends,
    /// without the call's token, as by a store that does not honour cancellation, unless
    /// <see cref="DeliveryHoldsHonourCancellation"/> is set. A <see cref="NotificationFailure"/> set
    /// meanwhile is thrown instead, as by a node that crashed before its write left it.
    /// </summary>
    public Func<NotificationDeliveryUpdate, Task>? HoldDeliveryUpdate { get; set; }

    /// <summary>
    /// True makes <see cref="HoldDeliveryUpdate"/> end once the call's token is cancelled, throwing as a store that honours
    /// cancellation does, and pass the token on to the inner store.
    /// </summary>
    public bool DeliveryHoldsHonourCancellation { get; set; }

    /// <summary>
    /// Called with each delivery update once the inner store has written it, whose answer comes once the returned task
    /// ends; a <see cref="NotificationFailure"/> set meanwhile is thrown instead, as by a node that crashed after its write
    /// landed.
    /// </summary>
    public Func<NotificationDeliveryUpdate, Task>? AfterDeliveryUpdate { get; set; }

    /// <summary>The delivery updates the inner store answered, each with its answer, in order.</summary>
    public ConcurrentQueue<(NotificationDeliveryUpdate Update, NotificationDelivery? Written)> DeliveryUpdates { get; } = new();

    /// <summary>
    /// Called with each rule's firing before it reaches the inner store; an exception it returns is thrown instead of
    /// writing, or after the write when <see cref="FiringAnswersLost"/> is set.
    /// </summary>
    public Func<NotificationFiring, Exception?>? FailFiring { get; set; }

    /// <summary>True makes a firing <see cref="FailFiring"/> fails reach the inner store first, as a write whose answer was lost.</summary>
    public bool FiringAnswersLost { get; set; }

    /// <summary>The rules' firings that reached this store, each with the inner store's answer, or null when it failed or refused it.</summary>
    public ConcurrentQueue<(NotificationFiring Firing, NotificationDelivery? Created)> Firings { get; } = new();

    /// <summary>
    /// Called with the lease token and each rule's evaluation before it reaches the inner store: it may change the store, as
    /// another node would meanwhile, or throw instead of evaluating.
    /// </summary>
    public Func<string, NotificationEvaluation, Task>? BeforeEvaluation { get; set; }

    /// <summary>The rules' evaluations that reached the inner store, each with its answer, in order.</summary>
    public ConcurrentQueue<(NotificationEvaluation Evaluation, NotificationEvaluationResult? Result)> Evaluations { get; } = new();

    /// <summary>How many digest passes reached the inner store.</summary>
    public int DigestPasses => Volatile.Read(ref _digestPasses);

    /// <summary>Makes each record of a clean stop fail with this exception.</summary>
    public Exception? StopRecordFailure { get; set; }

    /// <summary>True makes each record of a clean stop wait until its call is cancelled, as a store that hangs.</summary>
    public bool HoldStopRecords { get; set; }

    /// <summary>How many records of a clean stop reached this store.</summary>
    public int StopRecords => Volatile.Read(ref _stopRecords);

    public async Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        Interlocked.Increment(ref _notificationLeaseCalls);
        if ((NotificationFailure ?? NotificationLeaseFailure) is { } failure)
        {
            throw failure;
        }

        var taken = await inner.TakeNotificationLeaseAsync(node, leaseDuration, ct);
        return LoseNotificationTakeAnswers ? throw new TimeoutException("The take's answer was lost.") : taken;
    }

    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        Interlocked.Increment(ref _notificationLeaseCalls);
        return (NotificationFailure ?? NotificationLeaseFailure) is { } failure
            ? Task.FromException<DateTimeOffset?>(failure)
            : inner.RenewNotificationLeaseAsync(leaseToken, leaseDuration, ct);
    }

    public async Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct)
    {
        if (HoldNotificationReleases is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        return NotificationFailure is { } failure ? throw failure : await inner.ReleaseNotificationLeaseAsync(leaseToken, ct);
    }

    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => inner.GetNotificationLeaseAsync(ct);

    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        (NotificationFailure ?? PublishFailure) is { } failure
            ? Task.FromException<bool>(failure)
            : RefuseNotificationPublications ? Task.FromResult(false) : inner.PublishNotificationRulesAsync(leaseToken, rules, ct);

    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => inner.GetNotificationRulesAsync(ct);

    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        NotificationFailure is { } failure ? Task.FromException<NotificationDelivery?>(failure) : inner.CreateNotificationDeliveryAsync(leaseToken, delivery, ct);

    public async Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        if ((NotificationFailure ?? FailDeliveryUpdate?.Invoke(update)) is { } failure)
        {
            throw failure;
        }

        if (HoldDeliveryUpdate is { } hold)
        {
            if (DeliveryHoldsHonourCancellation)
            {
                await hold(update).WaitAsync(ct);
            }
            else
            {
                await hold(update);
                ct = CancellationToken.None;
            }

            if (NotificationFailure is { } crashed)
            {
                throw crashed;
            }
        }

        var written = await inner.UpdateNotificationDeliveryAsync(leaseToken, update, ct);
        DeliveryUpdates.Enqueue((update, written));
        if (AfterDeliveryUpdate is { } after)
        {
            await after(update);
            if (NotificationFailure is { } crashed)
            {
                throw crashed;
            }
        }

        return written;
    }

    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        inner.GetNotificationDeliveriesAsync(after, maxCount, ct);

    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        Interlocked.Increment(ref _dueDeliveryReads);
        return DueDeliveriesFailure is { } failure
            ? Task.FromException<IReadOnlyList<NotificationDelivery>>(failure)
            : inner.GetDueNotificationDeliveriesAsync(maxCount, ct);
    }

    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        inner.RequestNotificationTestAsync(rule, node, ct);

    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        inner.GetLatestNotificationDeliveriesAsync(state, maxCount, ct);

    public async Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct)
    {
        if (NotificationFailure is { } failure)
        {
            Firings.Enqueue((firing, null));
            throw failure;
        }

        var injected = FailFiring?.Invoke(firing);
        if (injected is not null && !FiringAnswersLost)
        {
            Firings.Enqueue((firing, null));
            throw injected;
        }

        var created = await inner.CreateRuleNotificationDeliveryAsync(leaseToken, firing, ct);
        Firings.Enqueue((firing, injected is null ? created : null));
        return injected is null ? created : throw injected;
    }

    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct)
    {
        if (NotificationFailure is { } failure)
        {
            return Task.FromException<IReadOnlyList<NotificationDelivery>?>(failure);
        }

        Interlocked.Increment(ref _digestPasses);
        return inner.CreateNotificationDigestsAsync(leaseToken, ct);
    }

    // Each delivery an evaluation created is recorded as the firing the store made for it, so Firings holds every one.
    public async Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct)
    {
        if (NotificationFailure is { } failure)
        {
            throw failure;
        }

        if (BeforeEvaluation is { } before)
        {
            await before(leaseToken, evaluation);
        }

        var result = await inner.EvaluateNotificationRuleAsync(leaseToken, evaluation, ct);
        Evaluations.Enqueue((evaluation, result));
        foreach (var created in result?.Deliveries ?? [])
        {
            Firings.Enqueue((
                new NotificationFiring
                {
                    Rule = created.Rule,
                    Subject = created.Subject,
                    Cooldown = evaluation.Rule.Cooldown,
                    MaxDeliveriesPerCooldown = evaluation.MaxDeliveriesPerCooldown,
                },
                created));
        }

        return result;
    }

    public async Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        Interlocked.Increment(ref _stopRecords);
        if (StopRecordFailure is { } failure)
        {
            throw failure;
        }

        if (HoldStopRecords)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        await inner.RecordNodeStoppedAsync(node, ct);
    }

    /// <summary>Thrown by every API key call instead of reading or writing anything.</summary>
    public Exception? ApiKeyFailure { get; set; }

    /// <summary>The FindApiKeyAsync calls that reached this store, failed ones included.</summary>
    public int ApiKeyLookups => Volatile.Read(ref _apiKeyLookups);

    /// <summary>Replaces each record FindApiKeyAsync finds, as a store that matches loosely or holds a newer value would.</summary>
    public Func<ApiKeyInfo, ApiKeyInfo>? ChangeApiKey { get; set; }

    public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) =>
        ApiKeyFailure is { } failure ? Task.FromException<bool>(failure) : CallAsync(() => inner.CreateApiKeyAsync(key, ct), null);

    public async Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        Interlocked.Increment(ref _apiKeyLookups);
        if (ApiKeyFailure is { } failure)
        {
            throw failure;
        }

        var found = await CallAsync(() => inner.FindApiKeyAsync(keyHash, ct), null);
        return found is not null && ChangeApiKey is { } change ? change(found) : found;
    }

    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) =>
        ApiKeyFailure is { } failure ? Task.FromException<IReadOnlyList<ApiKeyInfo>>(failure) : CallAsync(() => inner.GetApiKeysAsync(ct), null);

    public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) =>
        ApiKeyFailure is { } failure ? Task.FromException<ApiKeyRevocationOutcome>(failure) : CallAsync(() => inner.RevokeApiKeyAsync(name, ct), null);

    public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) =>
        ApiKeyFailure is { } failure ? Task.FromException<int>(failure) : CallAsync(() => inner.ExpireApiKeysAsync(now, ct), null);

    /// <summary>The WriteNodeSampleAsync calls that reached this store, failed ones included.</summary>
    public int SampleWrites => Volatile.Read(ref _sampleWrites);

    /// <summary>The sample of every WriteNodeSampleAsync call that reached this store, failed ones included, in order.</summary>
    public ConcurrentQueue<NodeSample> SamplesSent { get; } = new();

    /// <summary>Thrown by WriteNodeSampleAsync instead of writing the sample; null lets the writes through again.</summary>
    public Exception? SampleWriteFailure
    {
        get => Volatile.Read(ref _sampleWriteFailure);
        set => Volatile.Write(ref _sampleWriteFailure, value);
    }

    /// <summary>The GetNodeSamplesAsync calls that reached this store.</summary>
    public int SampleReads => Volatile.Read(ref _sampleReads);

    /// <summary>The RemoveNodeSamplesAsync calls that reached this store.</summary>
    public int SampleRemovals => Volatile.Read(ref _sampleRemovals);

    public async Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        SamplesSent.Enqueue(sample);
        Interlocked.Increment(ref _sampleWrites);
        if (SampleWriteFailure is { } failure)
        {
            throw failure;
        }

        await inner.WriteNodeSampleAsync(sample, ct);
    }

    public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        Interlocked.Increment(ref _sampleReads);
        return CallAsync(() => inner.GetNodeSamplesAsync(since, ct), null);
    }

    public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        Interlocked.Increment(ref _sampleRemovals);
        return CallAsync(() => inner.RemoveNodeSamplesAsync(before, maxCount, ct), null);
    }

    public async Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        if (LaunchFailure is { } failure)
        {
            throw failure;
        }

        if (HoldLaunchRecord is { } hold)
        {
            Interlocked.Increment(ref _heldLaunchRecords);
            await hold.WaitAsync(ct);
        }

        return await CallAsync(() => inner.RecordLaunchAsync(launch, keep, ct), null);
    }

    public async Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        var launches = await CallAsync(() => inner.GetLaunchesAsync(maxCount, ct), null);
        return ChangeLaunches is { } change ? change(launches) : launches;
    }

    /// <summary>Thrown by GetTagSummariesAsync instead of reading the page.</summary>
    public Exception? TagSummariesFailure { get; set; }

    public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) =>
        TagSummariesFailure is { } failure
            ? Task.FromException<TagSummaryList>(failure)
            : CallAsync(() => inner.GetTagSummariesAsync(page, ct), null);

    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) =>
        CallAsync(() => inner.GetThrottleKeysAsync(after, maxCount, ct), null);

    public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        Interlocked.Increment(ref _nodeReads);
        return CallAsync(() => inner.GetNodePageAsync(after, maxCount, ct), null);
    }

    public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        Interlocked.Increment(ref _sampleReads);
        return CallAsync(() => inner.GetSamplesOfNodesAsync(since, nodes, ct), null);
    }

    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
        CallAsync(() => inner.GetRecurringJobPageAsync(after, maxCount, ct), null);

    public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
        CallAsync(() => inner.GetLastOutcomesAsync(recurringJobNames, ct), null);

    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) =>
        ApiKeyFailure is { } failure ? Task.FromException<IReadOnlyList<ApiKeyInfo>>(failure) : CallAsync(() => inner.GetApiKeyPageAsync(dashboard, after, maxCount, ct), null);
    public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) =>
        ApiKeyFailure is { } failure ? Task.FromException<ApiKeyInfo?>(failure) : CallAsync(() => inner.FindApiKeyByNameAsync(name, ct), null);
    public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        Interlocked.Increment(ref _nodeReads);
        return CallAsync(() => inner.GetSeenNodePageAsync(heartbeatSince, sampleSince, after, maxCount, ct), null);
    }
    public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _nodeReads);
        return CallAsync(() => inner.GetLatestHeartbeatAsync(ct), null);
    }
    public async Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        try
        {
            if (RecurringReadFailure is { } failure)
            {
                throw failure;
            }

            if (TakeArmedReadFailure() is { } armed)
            {
                throw armed;
            }

            return await inner.GetRecurringJobAsync(name, ct);
        }
        finally
        {
            Interlocked.Increment(ref _recurringReads);
        }
    }





    public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) =>
        CallAsync(() => inner.GetQueuesAsync(after, maxCount, ct), null);

    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) =>
        AfterControlAsync(CallAsync(() => inner.SetConcurrencyKeyMaxAsync(key, max, ct), null));

    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) =>
        AfterControlAsync(CallAsync(() => inner.SetRateLimitAsync(key, limit, ct), null));

    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) => AfterControlAsync(inner.GetThrottlesAsync(ct));

    public async Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct)
    {
        Interlocked.Increment(ref _bulkCreateCalls);
        if (HoldBulkCreation is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (BulkCreateFailure is { } failure)
        {
            throw failure;
        }

        var creations = await inner.CreateJobsAsync(jobs, node, ct);
        if (BulkCreateAnswerLost is { } lost)
        {
            throw lost;
        }

        return ChangeBulkCreations is { } change ? change(creations)! : creations;
    }

    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.AddAsync(jobId, index, value, ct);

    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.RemoveAsync(jobId, index, value, ct);

    /// <summary>Thrown by QueryAsync, the secondary index's read, instead of reading the page.</summary>
    public Exception? IndexQueryFailure { get; set; }

    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        IndexQueryFailure is { } failure ? Task.FromException<IReadOnlyList<JobId>>(failure) : inner.QueryAsync(index, value, page, ct);

    public Task<long> CountAsync(string index, string value, CancellationToken ct) => inner.CountAsync(index, value, ct);

    private async Task HoldReadAsync(CancellationToken ct)
    {
        if (HoldReads is { } hold)
        {
            Interlocked.Increment(ref _readsHeldNow);
            try
            {
                await hold.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref _readsHeldNow);
            }
        }
    }

    private ClaimedJob? Corrupt(ClaimedJob? claimed)
    {
        if (claimed is null || (CorruptTraceParent is null && CorruptParameters is null && CorruptRetryDelays is null && CorruptTimeout is null))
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
                Timeout = CorruptTimeout ?? job.Timeout,
                LeaseOwner = job.LeaseOwner,
                LeaseExpiresAt = job.LeaseExpiresAt,
                ParentId = job.ParentId,
                TraceParent = CorruptTraceParent ?? job.TraceParent,
                TraceState = job.TraceState,
                Parameters = CorruptParameters is { } corrupt ? corrupt(job.Parameters)! : job.Parameters,
            },
            claimed.LeaseToken,
            claimed.Waited);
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

    private async Task HeldOutcomeAsync()
    {
        if (HoldOutcome is { } hold)
        {
            Interlocked.Increment(ref _heldOutcomes);
            await hold;
        }
    }

    private async Task<T> AfterControlAsync<T>(Task<T> call)
    {
        var result = await call;
        return ControlFailure is { } failure ? throw failure : result;
    }
}
