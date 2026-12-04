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
/// Passes every store call to <see cref="Inner"/> and tells <see cref="Called"/> its name first. A decorator derives from
/// it and overrides only what it changes: the record of what a run called, or one store rule broken on purpose. On its
/// own it changes nothing.
/// </summary>
internal class ForwardingJobStore(IJobStore inner) : IJobStore
{
    /// <summary>The store every call ends at.</summary>
    protected IJobStore Inner => inner;

    /// <summary>Told the name of every member called, before the call reaches <see cref="Inner"/>; nothing by default.</summary>
    /// <param name="member">The name of the <see cref="IJobStore"/> or <see cref="IJobIndex"/> member.</param>
    protected virtual void Called(string member)
    {
    }

    public virtual Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        Called(nameof(AddAsync));
        return Inner.AddAsync(jobId, index, value, ct);
    }

    public virtual Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        Called(nameof(RemoveAsync));
        return Inner.RemoveAsync(jobId, index, value, ct);
    }

    public virtual Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
    {
        Called(nameof(QueryAsync));
        return Inner.QueryAsync(index, value, page, ct);
    }

    public virtual Task<long> CountAsync(string index, string value, CancellationToken ct)
    {
        Called(nameof(CountAsync));
        return Inner.CountAsync(index, value, ct);
    }

    public virtual Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        Called(nameof(GetUtcNowAsync));
        return Inner.GetUtcNowAsync(ct);
    }

    public virtual Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        Called(nameof(GetSchemaAsync));
        return Inner.GetSchemaAsync(ct);
    }

    public virtual Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        Called(nameof(MigrateAsync));
        return Inner.MigrateAsync(ct);
    }

    public virtual Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        Called(nameof(GetCapabilitiesAsync));
        return Inner.GetCapabilitiesAsync(ct);
    }

    public virtual Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        Called(nameof(CreateJobAsync));
        return Inner.CreateJobAsync(job, node, ct);
    }

    public virtual Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        Called(nameof(GetJobAsync));
        return Inner.GetJobAsync(jobId, ct);
    }

    public virtual Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        Called(nameof(PromoteDueJobsAsync));
        return Inner.PromoteDueJobsAsync(maxCount, lookAhead, node, ct);
    }

    public virtual Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        Called(nameof(ClaimJobAsync));
        return Inner.ClaimJobAsync(claim, ct);
    }

    public virtual Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        Called(nameof(RenewLeaseAsync));
        return Inner.RenewLeaseAsync(jobId, leaseToken, leaseDuration, ct);
    }

    public virtual Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        Called(nameof(MarkJobSucceededAsync));
        return Inner.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, ct);
    }

    public virtual Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        Called(nameof(MarkJobFailedAsync));
        return Inner.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, parameters, ct);
    }

    public virtual Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        Called(nameof(GetJobHistoryAsync));
        return Inner.GetJobHistoryAsync(jobId, ct);
    }

    public virtual Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        Called(nameof(RecoverExpiredLeasesAsync));
        return Inner.RecoverExpiredLeasesAsync(maxCount, node, ct);
    }

    public virtual Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct)
    {
        Called(nameof(ReleaseJobAsync));
        return Inner.ReleaseJobAsync(jobId, leaseToken, node, ct);
    }

    public virtual Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        Called(nameof(CancelJobAsync));
        return Inner.CancelJobAsync(jobId, node, ct);
    }

    public virtual Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        Called(nameof(GetCancellationRequestsAsync));
        return Inner.GetCancellationRequestsAsync(node, ct);
    }

    public virtual Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure? failure,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        Called(nameof(MarkJobCancelledAsync));
        return Inner.MarkJobCancelledAsync(jobId, leaseToken, node, failure, parameters, ct);
    }

    public virtual Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct)
    {
        Called(nameof(RecordDetachmentAsync));
        return Inner.RecordDetachmentAsync(jobId, leaseToken, detachment, ct);
    }

    public virtual Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
    {
        Called(nameof(RequeueJobAsync));
        return Inner.RequeueJobAsync(jobId, node, requiredState, ct);
    }

    public virtual Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        Called(nameof(QueryDeadLetteredJobsAsync));
        return Inner.QueryDeadLetteredJobsAsync(query, page, ct);
    }

    public virtual Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        Called(nameof(DeleteJobAsync));
        return Inner.DeleteJobAsync(jobId, node, ct);
    }

    public virtual Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct)
    {
        Called(nameof(SetQueuePausedAsync));
        return Inner.SetQueuePausedAsync(queue, paused, ct);
    }

    public virtual Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct)
    {
        Called(nameof(SetQueueConcurrencyLimitAsync));
        return Inner.SetQueueConcurrencyLimitAsync(queue, limit, ct);
    }

    public virtual Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct)
    {
        Called(nameof(SetMaintenanceAsync));
        return Inner.SetMaintenanceAsync(maintenanceOn, ct);
    }

    public virtual Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        Called(nameof(GetProcessingControlsAsync));
        return Inner.GetProcessingControlsAsync(ct);
    }

    public virtual Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        Called(nameof(RecordHeartbeatAsync));
        return Inner.RecordHeartbeatAsync(heartbeat, ct);
    }

    public virtual Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct)
    {
        Called(nameof(ReturnUnroutableJobsAsync));
        return Inner.ReturnUnroutableJobsAsync(heartbeat, maxCount, ct);
    }

    public virtual Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter,
        TimeSpan nodeLostAfter,
        int maxCount,
        string node,
        CancellationToken ct)
    {
        Called(nameof(MarkUnroutableJobsAsync));
        return Inner.MarkUnroutableJobsAsync(unroutableAfter, nodeLostAfter, maxCount, node, ct);
    }

    public virtual Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        Called(nameof(GetNodesAsync));
        return Inner.GetNodesAsync(ct);
    }

    public virtual Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        Called(nameof(GetSchedulingLagAsync));
        return Inner.GetSchedulingLagAsync(ct);
    }

    public virtual Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        Called(nameof(GetRecurringJobsAsync));
        return Inner.GetRecurringJobsAsync(ct);
    }

    public virtual Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        Called(nameof(AddRecurringJobAsync));
        return Inner.AddRecurringJobAsync(job, ct);
    }

    public virtual Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        Called(nameof(CreateOccurrenceAsync));
        return Inner.CreateOccurrenceAsync(occurrence, node, ct);
    }

    public virtual Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        Called(nameof(StartWaitingOccurrencesAsync));
        return Inner.StartWaitingOccurrencesAsync(maxCount, node, ct);
    }

    public virtual Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        Called(nameof(GetOccurrencesAsync));
        return Inner.GetOccurrencesAsync(recurringJobName, ct);
    }

    public virtual Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetLatestOccurrencesAsync));
        return Inner.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);
    }

    public virtual Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention,
        TimeSpan cancelledRetention,
        TimeSpan deadLetteredRetention,
        int maxCount,
        string node,
        CancellationToken ct)
    {
        Called(nameof(RemoveExpiredJobsAsync));
        return Inner.RemoveExpiredJobsAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);
    }

    public virtual Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        Called(nameof(GetLastOutcomeAsync));
        return Inner.GetLastOutcomeAsync(recurringJobName, ct);
    }

    public virtual Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        Called(nameof(GetDueRecurringJobsAsync));
        return Inner.GetDueRecurringJobsAsync(maxCount, ct);
    }

    public virtual Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
    {
        Called(nameof(WriteRecurringJobAsync));
        return Inner.WriteRecurringJobAsync(write, node, ct);
    }

    public virtual Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetRecurringMissesAsync));
        return Inner.GetRecurringMissesAsync(after, maxCount, ct);
    }

    public virtual Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        Called(nameof(RemoveExpiredRecurringMissesAsync));
        return Inner.RemoveExpiredRecurringMissesAsync(retention, maxCount, ct);
    }

    public virtual Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        Called(nameof(ClaimJobByIdAsync));
        return Inner.ClaimJobByIdAsync(jobId, node, leaseDuration, ct);
    }

    public virtual Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        Called(nameof(GetQueueDepthsAsync));
        return Inner.GetQueueDepthsAsync(ct);
    }

    public virtual Task WaitForWorkAsync(CancellationToken ct)
    {
        Called(nameof(WaitForWorkAsync));
        return Inner.WaitForWorkAsync(ct);
    }

    public virtual Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        Called(nameof(GetJobCountsAsync));
        return Inner.GetJobCountsAsync(window, ct);
    }

    public virtual Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct)
    {
        Called(nameof(QueryJobsAsync));
        return Inner.QueryJobsAsync(query, page, ct);
    }

    public virtual Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        Called(nameof(TakeNotificationLeaseAsync));
        return Inner.TakeNotificationLeaseAsync(node, leaseDuration, ct);
    }

    public virtual Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        Called(nameof(RenewNotificationLeaseAsync));
        return Inner.RenewNotificationLeaseAsync(leaseToken, leaseDuration, ct);
    }

    public virtual Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct)
    {
        Called(nameof(ReleaseNotificationLeaseAsync));
        return Inner.ReleaseNotificationLeaseAsync(leaseToken, ct);
    }

    public virtual Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct)
    {
        Called(nameof(GetNotificationLeaseAsync));
        return Inner.GetNotificationLeaseAsync(ct);
    }

    public virtual Task<bool> PublishNotificationRulesAsync(
        string leaseToken,
        IReadOnlyList<PublishedNotificationRule> rules,
        CancellationToken ct)
    {
        Called(nameof(PublishNotificationRulesAsync));
        return Inner.PublishNotificationRulesAsync(leaseToken, rules, ct);
    }

    public virtual Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct)
    {
        Called(nameof(GetNotificationRulesAsync));
        return Inner.GetNotificationRulesAsync(ct);
    }

    public virtual Task<NotificationDelivery?> CreateNotificationDeliveryAsync(
        string leaseToken,
        NewNotificationDelivery delivery,
        CancellationToken ct)
    {
        Called(nameof(CreateNotificationDeliveryAsync));
        return Inner.CreateNotificationDeliveryAsync(leaseToken, delivery, ct);
    }

    public virtual Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(
        string leaseToken,
        NotificationDeliveryUpdate update,
        CancellationToken ct)
    {
        Called(nameof(UpdateNotificationDeliveryAsync));
        return Inner.UpdateNotificationDeliveryAsync(leaseToken, update, ct);
    }

    public virtual Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetNotificationDeliveriesAsync));
        return Inner.GetNotificationDeliveriesAsync(after, maxCount, ct);
    }

    public virtual Task<JobCreation?> CreateContinuationAsync(
        NewJob job,
        ContinuationCondition condition,
        string node,
        CancellationToken ct)
    {
        Called(nameof(CreateContinuationAsync));
        return Inner.CreateContinuationAsync(job, condition, node, ct);
    }

    public virtual Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
    {
        Called(nameof(CreateChainAsync));
        return Inner.CreateChainAsync(steps, node, ct);
    }

    public virtual Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        Called(nameof(CreateJobInTransactionAsync));
        return Inner.CreateJobInTransactionAsync(job, transaction, node, ct);
    }

    public virtual Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct)
    {
        Called(nameof(SetConcurrencyKeyMaxAsync));
        return Inner.SetConcurrencyKeyMaxAsync(key, max, ct);
    }

    public virtual Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct)
    {
        Called(nameof(SetRateLimitAsync));
        return Inner.SetRateLimitAsync(key, limit, ct);
    }

    public virtual Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct)
    {
        Called(nameof(GetThrottlesAsync));
        return Inner.GetThrottlesAsync(ct);
    }

    public virtual Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct)
    {
        Called(nameof(CreateJobsAsync));
        return Inner.CreateJobsAsync(jobs, node, ct);
    }

    public virtual Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct)
    {
        Called(nameof(MarkJobSucceededWithResultAsync));
        return Inner.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, parameters, result, ct);
    }

    public virtual Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct)
    {
        Called(nameof(GetJobResultAsync));
        return Inner.GetJobResultAsync(jobId, ct);
    }

    public virtual Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        Called(nameof(CreateBatchAsync));
        return Inner.CreateBatchAsync(batch, node, ct);
    }

    public virtual Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct)
    {
        Called(nameof(GetBatchAsync));
        return Inner.GetBatchAsync(batchId, ct);
    }

    public virtual Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention,
        TimeSpan cancelledRetention,
        TimeSpan deadLetteredRetention,
        int maxCount,
        string node,
        CancellationToken ct)
    {
        Called(nameof(RemoveExpiredBatchesAsync));
        return Inner.RemoveExpiredBatchesAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);
    }

    public virtual Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        Called(nameof(GetDueNotificationDeliveriesAsync));
        return Inner.GetDueNotificationDeliveriesAsync(maxCount, ct);
    }

    public virtual Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct)
    {
        Called(nameof(RequestNotificationTestAsync));
        return Inner.RequestNotificationTestAsync(rule, node, ct);
    }

    public virtual Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(
        NotificationDeliveryState? state,
        int maxCount,
        CancellationToken ct)
    {
        Called(nameof(GetLatestNotificationDeliveriesAsync));
        return Inner.GetLatestNotificationDeliveriesAsync(state, maxCount, ct);
    }

    public virtual Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct)
    {
        Called(nameof(AddJobTagAsync));
        return Inner.AddJobTagAsync(jobId, leaseToken, tag, ct);
    }

    public virtual Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(
        string leaseToken,
        NotificationFiring firing,
        CancellationToken ct)
    {
        Called(nameof(CreateRuleNotificationDeliveryAsync));
        return Inner.CreateRuleNotificationDeliveryAsync(leaseToken, firing, ct);
    }

    public virtual Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct)
    {
        Called(nameof(CreateNotificationDigestsAsync));
        return Inner.CreateNotificationDigestsAsync(leaseToken, ct);
    }

    public virtual Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct)
    {
        Called(nameof(AppendJobLogAsync));
        return Inner.AppendJobLogAsync(jobId, leaseToken, append, ct);
    }

    public virtual Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct)
    {
        Called(nameof(GetJobLogAsync));
        return Inner.GetJobLogAsync(jobId, ct);
    }

    public virtual Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct)
    {
        Called(nameof(SetJobProgressAsync));
        return Inner.SetJobProgressAsync(jobId, leaseToken, fraction, message, ct);
    }

    public virtual Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(
        string leaseToken,
        NotificationEvaluation evaluation,
        CancellationToken ct)
    {
        Called(nameof(EvaluateNotificationRuleAsync));
        return Inner.EvaluateNotificationRuleAsync(leaseToken, evaluation, ct);
    }

    public virtual Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        Called(nameof(RecordNodeStoppedAsync));
        return Inner.RecordNodeStoppedAsync(node, ct);
    }

    public virtual Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct)
    {
        Called(nameof(CreateApiKeyAsync));
        return Inner.CreateApiKeyAsync(key, ct);
    }

    public virtual Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        Called(nameof(FindApiKeyAsync));
        return Inner.FindApiKeyAsync(keyHash, ct);
    }

    public virtual Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct)
    {
        Called(nameof(GetApiKeysAsync));
        return Inner.GetApiKeysAsync(ct);
    }

    public virtual Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        Called(nameof(RevokeApiKeyAsync));
        return Inner.RevokeApiKeyAsync(name, ct);
    }

    public virtual Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        Called(nameof(ExpireApiKeysAsync));
        return Inner.ExpireApiKeysAsync(now, ct);
    }

    public virtual Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        Called(nameof(WriteNodeSampleAsync));
        return Inner.WriteNodeSampleAsync(sample, ct);
    }

    public virtual Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        Called(nameof(GetNodeSamplesAsync));
        return Inner.GetNodeSamplesAsync(since, ct);
    }

    public virtual Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        Called(nameof(RemoveNodeSamplesAsync));
        return Inner.RemoveNodeSamplesAsync(before, maxCount, ct);
    }

    public virtual Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        Called(nameof(RecordLaunchAsync));
        return Inner.RecordLaunchAsync(launch, keep, ct);
    }

    public virtual Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        Called(nameof(GetLaunchesAsync));
        return Inner.GetLaunchesAsync(maxCount, ct);
    }

    public virtual Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        Called(nameof(GetTagSummariesAsync));
        return Inner.GetTagSummariesAsync(page, ct);
    }

    public virtual Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetThrottleKeysAsync));
        return Inner.GetThrottleKeysAsync(after, maxCount, ct);
    }

    public virtual Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetNodePageAsync));
        return Inner.GetNodePageAsync(after, maxCount, ct);
    }

    public virtual Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        Called(nameof(GetSamplesOfNodesAsync));
        return Inner.GetSamplesOfNodesAsync(since, nodes, ct);
    }

    public virtual Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetRecurringJobPageAsync));
        return Inner.GetRecurringJobPageAsync(after, maxCount, ct);
    }

    public virtual Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct)
    {
        Called(nameof(GetLastOutcomesAsync));
        return Inner.GetLastOutcomesAsync(recurringJobNames, ct);
    }

    public virtual Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetApiKeyPageAsync));
        return Inner.GetApiKeyPageAsync(dashboard, after, maxCount, ct);
    }
    public virtual Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct)
    {
        Called(nameof(FindApiKeyByNameAsync));
        return Inner.FindApiKeyByNameAsync(name, ct);
    }
    public virtual Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetSeenNodePageAsync));
        return Inner.GetSeenNodePageAsync(heartbeatSince, sampleSince, after, maxCount, ct);
    }
    public virtual Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        Called(nameof(GetLatestHeartbeatAsync));
        return Inner.GetLatestHeartbeatAsync(ct);
    }
    public virtual Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        Called(nameof(GetRecurringJobAsync));
        return Inner.GetRecurringJobAsync(name, ct);
    }





    public virtual Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct)
    {
        Called(nameof(GetQueuesAsync));
        return Inner.GetQueuesAsync(after, maxCount, ct);
    }
}
