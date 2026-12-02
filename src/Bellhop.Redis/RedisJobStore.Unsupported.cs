using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Redis;

// The members this preview does not support yet: each throws NotSupportedException, before any I/O.
internal sealed partial class RedisJobStore
{
    /// <inheritdoc/>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobFailedAsync(JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobCancelledAsync(JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobRemoval> RemoveExpiredJobsAsync(TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task RecordNodeStoppedAsync(string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<long> CountAsync(string index, string value, CancellationToken ct) =>
        throw NotRunningJobs();
}
