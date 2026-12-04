using System.Data.Common;
using System.Net;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests;

public sealed class NoWorkerDashboardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-120")]
    [Trait("Req", "REQ-20")]
    public async Task WebApiWithTheClientAHandlerAndTheDashboard_ButNoWorker_NeverClaimsOrRunsTheJob()
    {
        var clock = new MovableClock();
        var store = new ClaimCountingStore(new InMemoryJobStore(clock));
        var handlers = new HandlerCount();
        await using var app = TestApp.Create(
            "Production",
            a => a.MapBellhopDashboard(TestApp.Path).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            bellhop: b => b.UseStore(store).AddClient().AddJob<WebJob, WebJobHandler>(),
            services: (services, _) => services.AddSingleton<TimeProvider>(clock).AddSingleton(handlers),
            recordingStore: false);
        await app.StartAsync();
        (await app.GetAsync("/jobs/api/access", new Principal("vic", "view"))).StatusCode.Should().Be(HttpStatusCode.OK, "the dashboard is mapped and served");

        var j = (await app.App.Services.GetRequiredService<IJobClient>().EnqueueAsync(new WebJob(), ct: Ct)).JobId;
        for (var i = 0; i < 100; i++)
        {
            clock.Now = clock.Now.AddDays(30);
            await Task.Delay(1, Ct);
        }

        (await store.GetJobAsync(j, Ct))!.State.Should().Be(JobState.Enqueued);
        store.Claims.Should().Be(0, "the web API makes no claim call");
        handlers.Constructed.Should().Be(0, "its handler is never constructed");
    }

    public sealed record WebJob : IJob;

    public sealed class HandlerCount
    {
        private int _constructed;

        public int Constructed => Volatile.Read(ref _constructed);

        public void Add() => Interlocked.Increment(ref _constructed);
    }

    public sealed class WebJobHandler : IJobHandler<WebJob>
    {
        public WebJobHandler(HandlerCount count) => count.Add();

        public Task HandleAsync(WebJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class MovableClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero).UtcTicks;

        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Passes every call to the in-memory store and counts the claims.</summary>
    private sealed class ClaimCountingStore(IJobStore inner) : IJobStore
    {
        private int _claims;

        public int Claims => Volatile.Read(ref _claims);

        public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
        {
            Interlocked.Increment(ref _claims);
            return inner.ClaimJobAsync(claim, ct);
        }

        public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => inner.GetUtcNowAsync(ct);

        public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => inner.GetSchemaAsync(ct);

        public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => inner.MigrateAsync(ct);

        public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) => inner.GetCapabilitiesAsync(ct);

        public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) => inner.CreateJobAsync(job, node, ct);

        public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct) =>
            inner.CreateJobInTransactionAsync(job, transaction, node, ct);

        public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
            inner.CreateContinuationAsync(job, condition, node, ct);

        public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
            inner.CreateChainAsync(steps, node, ct);

        public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
            inner.CreateBatchAsync(batch, node, ct);

        public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) => inner.GetBatchAsync(batchId, ct);

        public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
            TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
            inner.RemoveExpiredBatchesAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);

        public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) => inner.GetJobAsync(jobId, ct);

        public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) =>
            inner.PromoteDueJobsAsync(maxCount, lookAhead, node, ct);

        public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.RenewLeaseAsync(jobId, leaseToken, leaseDuration, ct);

        public Task<ResolvedContinuations?> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            inner.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, ct);

        public Task<ResolvedContinuations?> MarkJobFailedAsync(
            JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            inner.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, parameters, ct);

        public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) => inner.GetJobHistoryAsync(jobId, ct);

        public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) => inner.SetQueuePausedAsync(queue, paused, ct);

        public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
            inner.SetQueueConcurrencyLimitAsync(queue, limit, ct);

        public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) => inner.SetMaintenanceAsync(maintenanceOn, ct);

        public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) => inner.GetProcessingControlsAsync(ct);

        public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => inner.RecordHeartbeatAsync(heartbeat, ct);

        public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
            inner.ReturnUnroutableJobsAsync(heartbeat, maxCount, ct);

        public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
            TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
            inner.MarkUnroutableJobsAsync(unroutableAfter, nodeLostAfter, maxCount, node, ct);

        public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
            inner.RecoverExpiredLeasesAsync(maxCount, node, ct);

        public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
            inner.ReleaseJobAsync(jobId, leaseToken, node, ct);

        public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
            inner.CancelJobAsync(jobId, node, ct);

        public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
            inner.GetCancellationRequestsAsync(node, ct);

        public Task<ResolvedContinuations?> MarkJobCancelledAsync(
            JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            inner.MarkJobCancelledAsync(jobId, leaseToken, node, failure, parameters, ct);

        public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
            inner.RecordDetachmentAsync(jobId, leaseToken, detachment, ct);

        public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
            inner.AddJobTagAsync(jobId, leaseToken, tag, ct);

        public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
            inner.AppendJobLogAsync(jobId, leaseToken, append, ct);

        public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) => inner.GetJobLogAsync(jobId, ct);

        public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
            inner.SetJobProgressAsync(jobId, leaseToken, fraction, message, ct);

        public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
            inner.RequeueJobAsync(jobId, node, requiredState, ct);

        public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
            inner.QueryDeadLetteredJobsAsync(query, page, ct);

        public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
            inner.DeleteJobAsync(jobId, node, ct);

        public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => inner.GetNodesAsync(ct);

        public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => inner.GetSchedulingLagAsync(ct);

        public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) => inner.GetRecurringJobsAsync(ct);

        public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) => inner.AddRecurringJobAsync(job, ct);

        public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
            inner.CreateOccurrenceAsync(occurrence, node, ct);

        public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
            inner.StartWaitingOccurrencesAsync(maxCount, node, ct);

        public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
            inner.GetOccurrencesAsync(recurringJobName, ct);

        public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
            inner.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);

        public Task<JobRemoval> RemoveExpiredJobsAsync(
            TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
            inner.RemoveExpiredJobsAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);

        public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
            inner.GetLastOutcomeAsync(recurringJobName, ct);

        public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
            inner.GetDueRecurringJobsAsync(maxCount, ct);

        public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
            inner.WriteRecurringJobAsync(write, node, ct);

        public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
            inner.GetRecurringMissesAsync(after, maxCount, ct);

        public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
            inner.RemoveExpiredRecurringMissesAsync(retention, maxCount, ct);

        public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.ClaimJobByIdAsync(jobId, node, leaseDuration, ct);

        public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) => inner.GetQueueDepthsAsync(ct);

        public Task WaitForWorkAsync(CancellationToken ct) => inner.WaitForWorkAsync(ct);

        public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) => inner.GetJobCountsAsync(window, ct);

        public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
            inner.QueryJobsAsync(query, page, ct);

        public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.TakeNotificationLeaseAsync(node, leaseDuration, ct);

        public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
            inner.RenewNotificationLeaseAsync(leaseToken, leaseDuration, ct);

        public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) => inner.ReleaseNotificationLeaseAsync(leaseToken, ct);

        public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => inner.GetNotificationLeaseAsync(ct);

        public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
            inner.PublishNotificationRulesAsync(leaseToken, rules, ct);

        public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => inner.GetNotificationRulesAsync(ct);

        public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
            inner.CreateNotificationDeliveryAsync(leaseToken, delivery, ct);

        public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
            inner.UpdateNotificationDeliveryAsync(leaseToken, update, ct);

        public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
            inner.GetNotificationDeliveriesAsync(after, maxCount, ct);

        public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
            inner.GetDueNotificationDeliveriesAsync(maxCount, ct);

        public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
            inner.RequestNotificationTestAsync(rule, node, ct);

        public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
            inner.GetLatestNotificationDeliveriesAsync(state, maxCount, ct);

        public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
            inner.CreateRuleNotificationDeliveryAsync(leaseToken, firing, ct);

        public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
            inner.CreateNotificationDigestsAsync(leaseToken, ct);

        public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
            inner.EvaluateNotificationRuleAsync(leaseToken, evaluation, ct);

        public Task RecordNodeStoppedAsync(string node, CancellationToken ct) => inner.RecordNodeStoppedAsync(node, ct);

        public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) => inner.CreateApiKeyAsync(key, ct);

        public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) => inner.FindApiKeyAsync(keyHash, ct);

        public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) => inner.GetApiKeysAsync(ct);

        public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) => inner.RevokeApiKeyAsync(name, ct);

        public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) => inner.ExpireApiKeysAsync(now, ct);

        public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct) => inner.WriteNodeSampleAsync(sample, ct);

        public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct) => inner.GetNodeSamplesAsync(since, ct);

        public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) => inner.RemoveNodeSamplesAsync(before, maxCount, ct);

        public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) => inner.RecordLaunchAsync(launch, keep, ct);

        public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct) => inner.GetLaunchesAsync(maxCount, ct);

        public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) => inner.GetTagSummariesAsync(page, ct);

        public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) => inner.GetThrottleKeysAsync(after, maxCount, ct);

        public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct) => inner.GetNodePageAsync(after, maxCount, ct);

        public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct) =>
            inner.GetSamplesOfNodesAsync(since, nodes, ct);

        public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
            inner.GetRecurringJobPageAsync(after, maxCount, ct);

        public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
            inner.GetLastOutcomesAsync(recurringJobNames, ct);

        public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) => inner.GetApiKeyPageAsync(dashboard, after, maxCount, ct);
        public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) => inner.FindApiKeyByNameAsync(name, ct);
        public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) =>
            inner.GetSeenNodePageAsync(heartbeatSince, sampleSince, after, maxCount, ct);
        public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct) => inner.GetLatestHeartbeatAsync(ct);
        public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct) => inner.GetRecurringJobAsync(name, ct);





        public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) => inner.GetQueuesAsync(after, maxCount, ct);

        public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) => inner.SetConcurrencyKeyMaxAsync(key, max, ct);

        public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) => inner.SetRateLimitAsync(key, limit, ct);

        public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) => inner.GetThrottlesAsync(ct);

        public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
            inner.CreateJobsAsync(jobs, node, ct);

        public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
            inner.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, parameters, result, ct);

        public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) => inner.GetJobResultAsync(jobId, ct);

        public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.AddAsync(jobId, index, value, ct);

        public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => inner.RemoveAsync(jobId, index, value, ct);

        public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
            inner.QueryAsync(index, value, page, ct);

        public Task<long> CountAsync(string index, string value, CancellationToken ct) => inner.CountAsync(index, value, ct);
    }
}
