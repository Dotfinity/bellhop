using System.Collections.Concurrent;
using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A store that records its creation and every call, in the order they happen. Its schema state and reachability are
/// set by the test; migrating moves the stored version up, one version per migration.
/// </summary>
public sealed class RecordingJobStore : IJobStore
{
    private readonly ConcurrentQueue<string> _events;
    private bool _migrated;
    private Exception? _unreachable;

    public RecordingJobStore(ConcurrentQueue<string> events, int storedVersion = 1, int expectedVersion = 1)
    {
        _events = events;
        StoredVersion = storedVersion;
        ExpectedVersion = expectedVersion;
        _events.Enqueue("store created");
    }

    public const string Script = "BellhopSchema.GetScript(\"recording\", fromVersion)";

    public int StoredVersion { get; private set; }

    public int ExpectedVersion { get; }

    /// <summary>Thrown by every schema call, as by a store that cannot be reached; null lets the calls through again.</summary>
    public Exception? Unreachable
    {
        get => Volatile.Read(ref _unreachable);
        set => Volatile.Write(ref _unreachable, value);
    }

    /// <summary>Thrown by MigrateAsync once it has applied the migrations up to <see cref="MigrationFailsAfter"/>.</summary>
    public Exception? MigrationFailure { get; init; }

    public int? MigrationFailsAfter { get; init; }

    /// <summary>The version MigrateAsync stops at without failing; the expected version when null.</summary>
    public int? MigrationStopsAt { get; init; }

    /// <summary>The version another node migrated the store to before this node's MigrateAsync, which then applies nothing.</summary>
    public int? MigratedMeanwhileTo { get; init; }

    /// <summary>Thrown by GetSchemaAsync once MigrateAsync has run, as by a store that drops the connection after migrating.</summary>
    public Exception? ReadFailureAfterMigration { get; init; }

    /// <summary>What ToString gives; a connection string makes the store a trap for anything that prints it.</summary>
    public string? Description { get; init; }

    /// <summary>The recurring jobs every read returns, as stored at whatever schema version the store is at; none by default.</summary>
    public IReadOnlyList<RecurringJobRecord> RecurringJobs { get; init; } = [];

    public IReadOnlyList<SchemaMigration> Applied { get; private set; } = [];

    /// <summary>The clock GetUtcNowAsync reads; the default DateTimeOffset when null.</summary>
    public TimeProvider? Clock { get; set; }

    // Not recorded: a worker node reads the store's clock after each heartbeat, in the background, outside the start's order.
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => Task.FromResult(Clock?.GetUtcNow() ?? default);

    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        _events.Enqueue($"store {nameof(GetSchemaAsync)}");
        if (Unreachable is { } unreachable)
        {
            throw unreachable;
        }

        if (_migrated && ReadFailureAfterMigration is not null)
        {
            throw ReadFailureAfterMigration;
        }

        return Task.FromResult(new StoreSchema(StoredVersion, ExpectedVersion, Script));
    }

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        _events.Enqueue($"store {nameof(MigrateAsync)}");
        _migrated = true;
        if (MigratedMeanwhileTo is { } version)
        {
            StoredVersion = version;
            return Task.FromResult<IReadOnlyList<SchemaMigration>>([]);
        }

        var applied = new List<SchemaMigration>();
        var target = MigrationFailure is null ? MigrationStopsAt ?? ExpectedVersion : MigrationFailsAfter ?? StoredVersion;
        while (StoredVersion < target)
        {
            StoredVersion++;
            applied.Add(new SchemaMigration(StoredVersion, $"step {StoredVersion}"));
        }

        Applied = [.. Applied, .. applied];
        if (MigrationFailure is not null)
        {
            throw MigrationFailure;
        }

        return Task.FromResult<IReadOnlyList<SchemaMigration>>(applied);
    }

    public override string ToString() => Description ?? base.ToString()!;

    // The job operations are not recorded: the worker's promotion and claims poll in the background, outside the
    // start's order.
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(StoreCapabilities.None);

    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) => Task.FromResult<BatchInfo?>(null);

    public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BatchRemoval>>([]);

    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) => Task.FromResult<JobInfo?>(null);

    public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) =>
        Task.FromResult(new JobPromotion([], null));

    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) => Task.FromResult<ClaimedJob?>(null);

    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        Task.FromResult<DateTimeOffset?>(null);

    public Task<ResolvedContinuations?> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Task.FromResult<ResolvedContinuations?>(null);

    public Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Task.FromResult<ResolvedContinuations?>(null);

    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobTransition>?>(null);

    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) => Task.FromResult(false);

    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) =>
        Task.FromResult(new ProcessingControls { MaintenanceOn = false, Queues = [] });

    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobId>>([]);

    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobInfo>>([]);

    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
        Task.FromResult(LeaseRecovery.None);

    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
        Task.FromResult<JobCancellation?>(null);

    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobId>>([]);

    public Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Task.FromResult<ResolvedContinuations?>(null);

    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) => Task.FromResult(false);

    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
        Task.FromResult(JobLogAppendOutcome.NotHeld);

    public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) => Task.FromResult<JobLog?>(null);

    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
        Task.FromResult<JobRequeue?>(null);

    public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobId>>([]);

    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
        Task.FromResult<JobDeletion?>(null);

    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeRecord>>([]);

    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => Task.FromResult(TimeSpan.Zero);

    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) => Task.FromResult(RecurringJobs);

    public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct) =>
        Task.FromResult(RecurringJobs.FirstOrDefault(job => string.Equals(job.Name, name, StringComparison.Ordinal)));

    /// <summary>Records the call and accepts the job, but keeps nothing: the recurring jobs read back are always <see cref="RecurringJobs"/>.</summary>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        _events.Enqueue($"store {nameof(AddRecurringJobAsync)}");
        return Task.FromResult(true);
    }

    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        Record<OccurrenceDecision>(nameof(CreateOccurrenceAsync));

    // A background call, so it is not recorded: the startup order ends while the promotion duty runs.
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OccurrenceDecision>>([]);

    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
        Record<IReadOnlyList<RecurringOccurrence>>(nameof(GetOccurrencesAsync));

    public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<RecurringOccurrenceRun>>(nameof(GetLatestOccurrencesAsync));

    // A background call, so it is not recorded, as StartWaitingOccurrencesAsync is not.
    public Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        Task.FromResult(JobRemoval.None);

    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
        Record<RecurringJobOutcome?>(nameof(GetLastOutcomeAsync));

    // A background call, so it is not recorded: the startup order ends while the trigger duty runs.
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);

    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
        Record<RecurringJobWriteResult?>(nameof(WriteRecurringJobAsync));

    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<RecurringMiss>>(nameof(GetRecurringMissesAsync));

    // A background call, so it is not recorded, as RemoveExpiredJobsAsync is not.
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) => Task.FromResult(0);

    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
        Task.FromResult(new JobClaimById(JobClaimByIdOutcome.NotEnqueued));

    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) =>
        Record<IReadOnlyDictionary<string, long>>(nameof(GetQueueDepthsAsync));

    // Never completes, and is not recorded: an idle node waits on it between polls.
    public Task WaitForWorkAsync(CancellationToken ct) => new TaskCompletionSource().Task.WaitAsync(ct);

    public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) => Record<JobCounts>(nameof(GetJobCountsAsync));

    public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
        Record<IReadOnlyList<JobSummary>>(nameof(QueryJobsAsync));

    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
        Record<NotificationLease?>(nameof(TakeNotificationLeaseAsync));

    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        Record<DateTimeOffset?>(nameof(RenewNotificationLeaseAsync));

    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) => Record<bool>(nameof(ReleaseNotificationLeaseAsync));

    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => Record<NotificationLease?>(nameof(GetNotificationLeaseAsync));

    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        Record<bool>(nameof(PublishNotificationRulesAsync));

    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => Record<NotificationRuleSet?>(nameof(GetNotificationRulesAsync));

    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        Record<NotificationDelivery?>(nameof(CreateNotificationDeliveryAsync));

    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
        Record<NotificationDelivery?>(nameof(UpdateNotificationDeliveryAsync));

    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<NotificationDelivery>>(nameof(GetNotificationDeliveriesAsync));

    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<NotificationDelivery>>(nameof(GetDueNotificationDeliveriesAsync));

    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        Record<NotificationDelivery?>(nameof(RequestNotificationTestAsync));

    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<NotificationDelivery>>(nameof(GetLatestNotificationDeliveriesAsync));

    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
        Record<NotificationDelivery?>(nameof(CreateRuleNotificationDeliveryAsync));

    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
        Record<IReadOnlyList<NotificationDelivery>?>(nameof(CreateNotificationDigestsAsync));

    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        Record<NotificationEvaluationResult?>(nameof(EvaluateNotificationRuleAsync));

    // Called by the heartbeat duty as it stops, in the background, so it is not recorded, as heartbeats are not.
    public Task RecordNodeStoppedAsync(string node, CancellationToken ct) => Task.CompletedTask;

    public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) => Task.FromResult(false);

    public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) => Task.FromResult<ApiKeyInfo?>(null);

    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiKeyInfo>>([]);

    public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) => Task.FromResult(ApiKeyRevocationOutcome.NotFound);

    public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);

    public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeSample>>([]);

    public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) => Task.FromResult(0);

    public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) => Task.FromResult(0L);

    public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<LaunchInfo>>([]);

    public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) => Task.FromResult(new TagSummaryList { Tags = [] });

    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<ThrottleKeyState>>([]);

    public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<NodeRecord>>([]);

    public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NodeSample>>([]);

    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);

    public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, RecurringJobOutcome>>(new Dictionary<string, RecurringJobOutcome>());

    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiKeyInfo>>([]);
    public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) => Task.FromResult<ApiKeyInfo?>(null);
    public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<SeenNode>>([]);
    public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct) => Task.FromResult<DateTimeOffset?>(null);




    public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) => Task.FromResult<IReadOnlyList<QueueSummary>>([]);

    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) => Task.FromResult(false);

    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ThrottleSettings>>([]);

    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
        Task.FromResult<ResolvedContinuations?>(null);

    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) => Task.FromResult<StoredResult?>(null);

    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => Record<bool>(nameof(AddAsync));

    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => Record<bool>(nameof(RemoveAsync));

    public Task<long> CountAsync(string index, string value, CancellationToken ct) => Record<long>(nameof(CountAsync));

    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        Record<IReadOnlyList<JobId>>(nameof(QueryAsync));

    private Task<T> Record<T>(string call)
    {
        _events.Enqueue($"store {call}");
        return Task.FromResult(default(T)!);
    }
}
