using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.EntityFrameworkCore;

namespace Bellhop.BuildTooling.Sample;

/// <summary>Appends one line per event to the file a test names, so the test can read what a tool's run did.</summary>
public sealed class Recorder(string? path)
{
    public const string FileVariable = "BELLHOP_SAMPLE_RECORD";

    private readonly Lock _gate = new();

    public void Write(string line)
    {
        if (path is null)
        {
            return;
        }

        lock (_gate)
        {
            File.AppendAllLines(path, [line]);
        }
    }
}

/// <summary>Records its creation and every call; a tool run that starts nothing records neither.</summary>
public sealed class RecordingJobStore : IJobStore
{
    private readonly Recorder _recorder;

    public RecordingJobStore(Recorder recorder)
    {
        _recorder = recorder;
        _recorder.Write("store created");
    }

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => Record<DateTimeOffset>(nameof(GetUtcNowAsync));

    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        _recorder.Write($"store {nameof(GetSchemaAsync)}");
        return Task.FromResult(new StoreSchema(1, 1));
    }

    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        _recorder.Write($"store {nameof(MigrateAsync)}");
        return Task.FromResult<IReadOnlyList<SchemaMigration>>([]);
    }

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

    public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        _recorder.Write($"store {nameof(PromoteDueJobsAsync)}");
        return Task.FromResult(new JobPromotion([], null));
    }

    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        _recorder.Write($"store {nameof(ClaimJobAsync)}");
        return Task.FromResult<ClaimedJob?>(null);
    }

    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        Record<DateTimeOffset?>(nameof(RenewLeaseAsync));

    public Task<ResolvedContinuations?> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Record<ResolvedContinuations?>(nameof(MarkJobSucceededAsync));

    public Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Record<ResolvedContinuations?>(nameof(MarkJobFailedAsync));

    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        Record<IReadOnlyList<JobTransition>?>(nameof(GetJobHistoryAsync));

    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) => Record<bool>(nameof(SetQueuePausedAsync));

    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
        Record<bool>(nameof(SetQueueConcurrencyLimitAsync));

    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) => Record<bool>(nameof(SetMaintenanceAsync));

    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) =>
        Record<ProcessingControls>(nameof(GetProcessingControlsAsync));

    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => Record<bool>(nameof(RecordHeartbeatAsync));

    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<JobId>>(nameof(ReturnUnroutableJobsAsync));

    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
        Record<IReadOnlyList<JobInfo>>(nameof(MarkUnroutableJobsAsync));

    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
        Record<LeaseRecovery>(nameof(RecoverExpiredLeasesAsync));

    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
        Record<bool>(nameof(ReleaseJobAsync));

    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
        Record<JobCancellation?>(nameof(CancelJobAsync));

    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
        Record<IReadOnlyList<JobId>>(nameof(GetCancellationRequestsAsync));

    public Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Record<ResolvedContinuations?>(nameof(MarkJobCancelledAsync));

    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
        Record<bool>(nameof(RecordDetachmentAsync));

    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
        Record<bool>(nameof(AddJobTagAsync));

    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
        Record<JobLogAppendOutcome>(nameof(AppendJobLogAsync));

    public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) => Record<JobLog?>(nameof(GetJobLogAsync));

    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
        Record<bool>(nameof(SetJobProgressAsync));

    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
        Record<JobRequeue?>(nameof(RequeueJobAsync));

    public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
        Record<IReadOnlyList<JobId>>(nameof(QueryDeadLetteredJobsAsync));

    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
        Record<JobDeletion?>(nameof(DeleteJobAsync));

    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => Record<IReadOnlyList<NodeRecord>>(nameof(GetNodesAsync));

    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => Record<TimeSpan>(nameof(GetSchedulingLagAsync));

    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) =>
        Record<IReadOnlyList<RecurringJobRecord>>(nameof(GetRecurringJobsAsync));

    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) => Record<bool>(nameof(AddRecurringJobAsync));

    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        Record<OccurrenceDecision>(nameof(CreateOccurrenceAsync));

    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        _recorder.Write($"store {nameof(StartWaitingOccurrencesAsync)}");
        return Task.FromResult<IReadOnlyList<OccurrenceDecision>>([]);
    }

    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
        Record<IReadOnlyList<RecurringOccurrence>>(nameof(GetOccurrencesAsync));

    public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<RecurringOccurrenceRun>>(nameof(GetLatestOccurrencesAsync));

    public Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        _recorder.Write($"store {nameof(RemoveExpiredJobsAsync)}");
        return Task.FromResult(JobRemoval.None);
    }

    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
        Record<RecurringJobOutcome?>(nameof(GetLastOutcomeAsync));

    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        _recorder.Write($"store {nameof(GetDueRecurringJobsAsync)}");
        return Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);
    }

    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
        Record<RecurringJobWriteResult?>(nameof(WriteRecurringJobAsync));

    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        _recorder.Write($"store {nameof(GetRecurringMissesAsync)}");
        return Task.FromResult<IReadOnlyList<RecurringMiss>>([]);
    }

    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
        Record<int>(nameof(RemoveExpiredRecurringMissesAsync));

    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
        Record<JobClaimById>(nameof(ClaimJobByIdAsync));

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

    public Task RecordNodeStoppedAsync(string node, CancellationToken ct) => Record<bool>(nameof(RecordNodeStoppedAsync));

    public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) => Record<bool>(nameof(CreateApiKeyAsync));

    public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) => Record<ApiKeyInfo?>(nameof(FindApiKeyAsync));

    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) => Record<IReadOnlyList<ApiKeyInfo>>(nameof(GetApiKeysAsync));

    public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) => Record<ApiKeyRevocationOutcome>(nameof(RevokeApiKeyAsync));

    public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) => Record<int>(nameof(ExpireApiKeysAsync));

    public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct) => Record<bool>(nameof(WriteNodeSampleAsync));

    public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct) =>
        Record<IReadOnlyList<NodeSample>>(nameof(GetNodeSamplesAsync));

    public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) => Record<int>(nameof(RemoveNodeSamplesAsync));

    public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) => Record<long>(nameof(RecordLaunchAsync));

    public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct) => Record<IReadOnlyList<LaunchInfo>>(nameof(GetLaunchesAsync));

    public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) => Record<TagSummaryList>(nameof(GetTagSummariesAsync));

    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<ThrottleKeyState>>(nameof(GetThrottleKeysAsync));

    public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<NodeRecord>>(nameof(GetNodePageAsync));

    public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct) =>
        Record<IReadOnlyList<NodeSample>>(nameof(GetSamplesOfNodesAsync));

    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<RecurringJobRecord>>(nameof(GetRecurringJobPageAsync));

    public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
        Record<IReadOnlyDictionary<string, RecurringJobOutcome>>(nameof(GetLastOutcomesAsync));

    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<ApiKeyInfo>>(nameof(GetApiKeyPageAsync));
    public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) =>
        Record<ApiKeyInfo?>(nameof(FindApiKeyByNameAsync));
    public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<SeenNode>>(nameof(GetSeenNodePageAsync));
    public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct) => Record<DateTimeOffset?>(nameof(GetLatestHeartbeatAsync));
    public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct) => Record<RecurringJobRecord?>(nameof(GetRecurringJobAsync));





    public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) =>
        Record<IReadOnlyList<QueueSummary>>(nameof(GetQueuesAsync));

    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) => Record<bool>(nameof(SetConcurrencyKeyMaxAsync));

    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) => Record<bool>(nameof(SetRateLimitAsync));

    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) =>
        Record<IReadOnlyList<ThrottleSettings>>(nameof(GetThrottlesAsync));

    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        throw new NotSupportedException("The recording store keeps no jobs.");

    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
        Record<ResolvedContinuations?>(nameof(MarkJobSucceededWithResultAsync));

    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) => Record<StoredResult?>(nameof(GetJobResultAsync));

    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => Record<bool>(nameof(AddAsync));

    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => Record<bool>(nameof(RemoveAsync));

    public Task<long> CountAsync(string index, string value, CancellationToken ct) => Record<long>(nameof(CountAsync));

    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        Record<IReadOnlyList<JobId>>(nameof(QueryAsync));

    private Task<T> Record<T>(string call)
    {
        _recorder.Write($"store {call}");
        return Task.FromResult(default(T)!);
    }
}

/// <summary>Records Bellhop's log events by name, so a test sees whether the node or the worker started.</summary>
public sealed class RecordingLoggerProvider(Recorder recorder) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, recorder);

    public void Dispose()
    {
    }

    private sealed class RecordingLogger(string category, Recorder recorder) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => category.StartsWith("Bellhop", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                recorder.Write($"log {eventId.Name}");
            }
        }
    }
}

public sealed class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
}

public sealed class Order
{
    public int Id { get; set; }
}
