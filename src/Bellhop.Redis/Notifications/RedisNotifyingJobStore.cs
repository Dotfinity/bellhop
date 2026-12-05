using System.Data.Common;
using System.Runtime.ExceptionServices;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Redis.Notifications;

/// <summary>
/// A store that keeps its jobs elsewhere, typically in SQL, with Redis wake-ups added: every call passes to the inner
/// store unchanged, a write that may have made work available publishes on Redis, and the wait for work also ends on the
/// wake-ups other nodes publish.
/// </summary>
/// <remarks>
/// <para>
/// The inner store stays the only source of truth: on Redis the store sends only PUBLISH, SUBSCRIBE and UNSUBSCRIBE, on
/// the namespace's wake channel and the controls channel the Redis store uses, never reads or writes a key, and ignores
/// what a message holds. A signal only makes a claim come sooner; the claim reads the inner store as a poll does.
/// </para>
/// <para>
/// A write publishes on the wake channel when its result shows a job entered Enqueued: one created, promoted, released,
/// requeued, returned, recovered, or a continuation or occurrence it released or started; and on the controls channel
/// when it resumed a queue, changed a queue's concurrency limit or a throttle, or turned the maintenance pause off. The
/// publish starts after the inner call returned and is never awaited, so Redis never delays or fails a store call (see
/// <see cref="RedisWakePublisher"/>). A run that ends while holding a concurrency key or a slot of a queue's limit
/// publishes nothing, as the PostgreSQL store's NOTIFY does not either: the work it admits is found at the next poll.
/// A store member that comes to move jobs into Enqueued, or to change what admits claims, must be added here too.
/// </para>
/// </remarks>
internal sealed class RedisNotifyingJobStore : IJobStore, IAsyncDisposable, IDisposable
{
    private readonly IJobStore _inner;
    private readonly bool _ownsInner;
    private readonly RedisConnection _connection;
    private readonly RedisWakeups _wakeups;
    private readonly RedisWakePublisher _publisher;
    private int _disposed;

    /// <summary>Wraps a store for a namespace. Does no I/O: the first wait subscribes, and the first publish connects.</summary>
    /// <param name="inner">The store that keeps the jobs.</param>
    /// <param name="ownsInner">Whether this store disposes <paramref name="inner"/> with itself.</param>
    /// <param name="connection">The Redis connection, which this store disposes with itself.</param>
    /// <param name="options">The options, for the prefix of the channel names.</param>
    /// <param name="namespaceName">The namespace the inner store works in, which names the wake channel.</param>
    /// <param name="loggerFactory">Creates the logger of the publishes and subscriptions.</param>
    /// <exception cref="InvalidOperationException"><paramref name="inner"/> is the Redis store, which wakes its nodes itself.</exception>
    /// <exception cref="OptionsValidationException">The prefix is not valid.</exception>
    /// <exception cref="ArgumentException"><paramref name="namespaceName"/> is not a valid namespace.</exception>
    public RedisNotifyingJobStore(
        IJobStore inner,
        bool ownsInner,
        RedisConnection connection,
        RedisNotificationOptions options,
        string namespaceName,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        if (inner is RedisJobStore)
        {
            throw new InvalidOperationException(
                "UseRedisNotifications was combined with UseRedis, but the Redis store already wakes its nodes through " +
                "Redis itself. UseRedisNotifications adds Redis wake-ups to a store that keeps its jobs elsewhere, such as " +
                "UsePostgres, UseSqlServer or UseSqlite; remove it.");
        }

        if (!RedisKeyPrefix.IsValid(options.KeyPrefix))
        {
            var value = options.KeyPrefix is null ? "null" : $"\"{options.KeyPrefix}\"";
            throw new OptionsValidationException(
                nameof(RedisNotificationOptions),
                typeof(RedisNotificationOptions),
                [
                    $"{nameof(RedisNotificationOptions)}.{nameof(RedisNotificationOptions.KeyPrefix)} is {value}; {RedisKeyPrefix.Rule}. " +
                    $"Set it in UseRedisNotifications to a prefix such as \"{RedisKeyPrefix.Default}\", or leave it unset for the default.",
                ]);
        }

        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        _inner = inner;
        _ownsInner = ownsInner;
        _connection = connection;
        Keys = new RedisKeys(options.KeyPrefix, namespaceName);
        var logger = loggerFactory.CreateLogger<RedisNotifyingJobStore>();
        _wakeups = new RedisWakeups(connection, Keys, logger);
        _publisher = new RedisWakePublisher(connection, Keys, logger);
    }

    /// <summary>The store that keeps the jobs.</summary>
    internal IJobStore Inner => _inner;

    /// <summary>The channel names.</summary>
    internal RedisKeys Keys { get; }

    /// <summary>The connection, for the checks of which multiplexer the store uses.</summary>
    internal RedisConnection Connection => _connection;

    /// <inheritdoc/>
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => _inner.GetUtcNowAsync(ct);

    /// <inheritdoc/>
    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => _inner.GetSchemaAsync(ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => _inner.MigrateAsync(ct);

    /// <inheritdoc/>
    /// <remarks>
    /// The inner store's, with <see cref="StoreCapabilities.PushNotifications"/>: the wake-ups end the waits for work. A
    /// job created in the application's own transaction (<see cref="CreateJobInTransactionAsync"/>) is the exception: it
    /// wakes no node, and is found at the next poll.
    /// </remarks>
    public async Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) =>
        await _inner.GetCapabilitiesAsync(ct).ConfigureAwait(false) | StoreCapabilities.PushNotifications;

    /// <inheritdoc/>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.CreateJobAsync(job, node, ct), static creation => Enqueued(creation));

    /// <inheritdoc/>
    /// <remarks>
    /// Publishes nothing, though <see cref="GetCapabilitiesAsync"/> reports push notifications: the job becomes visible
    /// only when the application commits, which Bellhop does not see, and a signal sent now would reach the other nodes
    /// before they can see the job. It is found at their next poll, within PollInterval, as without Redis.
    /// </remarks>
    public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct) =>
        _inner.CreateJobInTransactionAsync(job, transaction, node, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.CreateJobsAsync(jobs, node, ct), static creations => creations.Any(Enqueued));

    /// <inheritdoc/>
    public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.CreateContinuationAsync(job, condition, node, ct), static creation => Enqueued(creation));

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.CreateChainAsync(steps, node, ct), static creations => creations.Any(Enqueued));

    /// <inheritdoc/>
    public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.CreateBatchAsync(batch, node, ct),
            static creation => creation.Members.Any(Enqueued) || creation.Continuations.Any(Enqueued));

    /// <inheritdoc/>
    public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) => _inner.GetBatchAsync(batchId, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.RemoveExpiredBatchesAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct),
            static removals => removals.Any(removal => Released(removal.Continuations)));

    /// <inheritdoc/>
    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) => _inner.GetJobAsync(jobId, ct);

    /// <inheritdoc/>
    public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.PromoteDueJobsAsync(maxCount, lookAhead, node, ct), static promotion => promotion.Promoted.Count > 0);

    /// <inheritdoc/>
    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) => _inner.ClaimJobAsync(claim, ct);

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        _inner.RenewLeaseAsync(jobId, leaseToken, leaseDuration, ct);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        WakeAfterAsync(_inner.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, ct), static resolved => Released(resolved));

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct) =>
        WakeAfterAsync(
            _inner.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, parameters, result, ct),
            static resolved => Released(resolved));

    /// <inheritdoc/>
    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) => _inner.GetJobResultAsync(jobId, ct);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct) =>
        WakeAfterAsync(
            _inner.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, parameters, ct),
            static resolved => Released(resolved));

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) =>
        _inner.GetJobHistoryAsync(jobId, ct);

    /// <inheritdoc/>
    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) =>
        ControlsAfterAsync(_inner.SetQueuePausedAsync(queue, paused, ct), mayAdmit: !paused);

    /// <inheritdoc/>
    /// <remarks>Publishes on every change, as which way the limit moved is not known here; a lowered one admits nothing.</remarks>
    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
        ControlsAfterAsync(_inner.SetQueueConcurrencyLimitAsync(queue, limit, ct), mayAdmit: true);

    /// <inheritdoc/>
    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) =>
        ControlsAfterAsync(_inner.SetMaintenanceAsync(maintenanceOn, ct), mayAdmit: !maintenanceOn);

    /// <inheritdoc/>
    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) => _inner.GetProcessingControlsAsync(ct);

    /// <inheritdoc/>
    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => _inner.RecordHeartbeatAsync(heartbeat, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
        WakeAfterAsync(_inner.ReturnUnroutableJobsAsync(heartbeat, maxCount, ct), static returned => returned.Count > 0);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
        _inner.MarkUnroutableJobsAsync(unroutableAfter, nodeLostAfter, maxCount, node, ct);

    /// <inheritdoc/>
    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.RecoverExpiredLeasesAsync(maxCount, node, ct),
            static recovery => AnyEnqueued(recovery) || Released(recovery.Continuations));

    /// <inheritdoc/>
    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.ReleaseJobAsync(jobId, leaseToken, node, ct), static released => released);

    /// <inheritdoc/>
    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.CancelJobAsync(jobId, node, ct), static cancellation => Released(cancellation?.Continuations));

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
        _inner.GetCancellationRequestsAsync(node, ct);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.MarkJobCancelledAsync(jobId, leaseToken, node, failure, parameters, ct),
            static resolved => Released(resolved));

    /// <inheritdoc/>
    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
        _inner.RecordDetachmentAsync(jobId, leaseToken, detachment, ct);

    /// <inheritdoc/>
    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
        _inner.AddJobTagAsync(jobId, leaseToken, tag, ct);

    /// <inheritdoc/>
    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
        _inner.AppendJobLogAsync(jobId, leaseToken, append, ct);

    /// <inheritdoc/>
    public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) => _inner.GetJobLogAsync(jobId, ct);

    /// <inheritdoc/>
    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
        _inner.SetJobProgressAsync(jobId, leaseToken, fraction, message, ct);

    /// <inheritdoc/>
    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.RequeueJobAsync(jobId, node, requiredState, ct),
            static requeue => requeue?.Outcome == JobRequeueOutcome.Requeued);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
        _inner.QueryDeadLetteredJobsAsync(query, page, ct);

    /// <inheritdoc/>
    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.DeleteJobAsync(jobId, node, ct), static deletion => Released(deletion?.Continuations));

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => _inner.GetNodesAsync(ct);

    /// <inheritdoc/>
    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => _inner.GetSchedulingLagAsync(ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) => _inner.GetRecurringJobsAsync(ct);

    /// <inheritdoc/>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) => _inner.AddRecurringJobAsync(job, ct);

    /// <inheritdoc/>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.CreateOccurrenceAsync(occurrence, node, ct), static decision => Started(decision));

    /// <inheritdoc/>
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
        WakeAfterAsync(_inner.StartWaitingOccurrencesAsync(maxCount, node, ct), static decisions => decisions.Any(Started));

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
        _inner.GetOccurrencesAsync(recurringJobName, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
        _inner.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);

    /// <inheritdoc/>
    public Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.RemoveExpiredJobsAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct),
            static removal => Released(removal.Continuations));

    /// <inheritdoc/>
    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
        _inner.GetLastOutcomeAsync(recurringJobName, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
        _inner.GetDueRecurringJobsAsync(maxCount, ct);

    /// <inheritdoc/>
    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
        WakeAfterAsync(
            _inner.WriteRecurringJobAsync(write, node, ct),
            static written => written is not null && written.Occurrences.Any(Started));

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
        _inner.GetRecurringMissesAsync(after, maxCount, ct);

    /// <inheritdoc/>
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
        _inner.RemoveExpiredRecurringMissesAsync(retention, maxCount, ct);

    /// <inheritdoc/>
    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
        _inner.ClaimJobByIdAsync(jobId, node, leaseDuration, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) => _inner.GetQueueDepthsAsync(ct);

    /// <inheritdoc/>
    /// <remarks>
    /// Completes when the inner store's wait or the Redis wake-ups complete, and cancels the other. The first call
    /// subscribes, with SUBSCRIBE, to the namespace's wake channel and the controls channel, and completes at once, as
    /// work may have arrived before. While Redis is unavailable only the inner store's wait and the caller's polling
    /// remain: the loss and the return of the subscription are logged (4302, 4303), a failed first subscription too
    /// (4304), and the next call subscribes again.
    /// </remarks>
    public async Task WaitForWorkAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inner = StartAsync(_inner.WaitForWorkAsync, either.Token);
        var wakeups = StartAsync(_wakeups.WaitAsync, either.Token);
        var first = await Task.WhenAny(inner, wakeups).ConfigureAwait(false);
        if (first == wakeups && !wakeups.IsCompletedSuccessfully)
        {
            // The wake-ups end otherwise only for ct, which ends the inner store's wait too, or at their disposal, which is
            // no news: the inner store's wait decides, so a cancelled call always ends as cancelled.
            Observe(wakeups);
            await inner.ConfigureAwait(false);
            return;
        }

        await either.CancelAsync().ConfigureAwait(false);
        Observe(first == inner ? wakeups : inner);
        await first.ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) => _inner.GetJobCountsAsync(window, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
        _inner.QueryJobsAsync(query, page, ct);

    /// <inheritdoc/>
    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
        _inner.TakeNotificationLeaseAsync(node, leaseDuration, ct);

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        _inner.RenewNotificationLeaseAsync(leaseToken, leaseDuration, ct);

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) =>
        _inner.ReleaseNotificationLeaseAsync(leaseToken, ct);

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => _inner.GetNotificationLeaseAsync(ct);

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        _inner.PublishNotificationRulesAsync(leaseToken, rules, ct);

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => _inner.GetNotificationRulesAsync(ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        _inner.CreateNotificationDeliveryAsync(leaseToken, delivery, ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
        _inner.UpdateNotificationDeliveryAsync(leaseToken, update, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        _inner.GetNotificationDeliveriesAsync(after, maxCount, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
        _inner.GetDueNotificationDeliveriesAsync(maxCount, ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        _inner.RequestNotificationTestAsync(rule, node, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(
        NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        _inner.GetLatestNotificationDeliveriesAsync(state, maxCount, ct);

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
        _inner.CreateRuleNotificationDeliveryAsync(leaseToken, firing, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
        _inner.CreateNotificationDigestsAsync(leaseToken, ct);

    /// <inheritdoc/>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(
        string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        _inner.EvaluateNotificationRuleAsync(leaseToken, evaluation, ct);

    /// <inheritdoc/>
    public Task RecordNodeStoppedAsync(string node, CancellationToken ct) => _inner.RecordNodeStoppedAsync(node, ct);

    /// <inheritdoc/>
    public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) => _inner.CreateApiKeyAsync(key, ct);

    /// <inheritdoc/>
    public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) => _inner.FindApiKeyAsync(keyHash, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) => _inner.GetApiKeysAsync(ct);

    /// <inheritdoc/>
    public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) => _inner.RevokeApiKeyAsync(name, ct);

    /// <inheritdoc/>
    public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) => _inner.ExpireApiKeysAsync(now, ct);

    /// <inheritdoc/>
    public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct) => _inner.WriteNodeSampleAsync(sample, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct) => _inner.GetNodeSamplesAsync(since, ct);

    /// <inheritdoc/>
    public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) =>
        _inner.RemoveNodeSamplesAsync(before, maxCount, ct);

    /// <inheritdoc/>
    public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) => _inner.RecordLaunchAsync(launch, keep, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct) => _inner.GetLaunchesAsync(maxCount, ct);

    /// <inheritdoc/>
    public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) => _inner.GetTagSummariesAsync(page, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) =>
        _inner.GetThrottleKeysAsync(after, maxCount, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct) =>
        _inner.GetSamplesOfNodesAsync(since, nodes, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
        _inner.GetRecurringJobPageAsync(after, maxCount, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
        _inner.GetLastOutcomesAsync(recurringJobNames, ct);

    /// <inheritdoc/>
    public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct) => _inner.GetRecurringJobAsync(name, ct);

    /// <inheritdoc/>
    public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct) => _inner.GetLatestHeartbeatAsync(ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) =>
        _inner.GetSeenNodePageAsync(heartbeatSince, sampleSince, after, maxCount, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) =>
        _inner.GetApiKeyPageAsync(dashboard, after, maxCount, ct);

    /// <inheritdoc/>
    public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) => _inner.FindApiKeyByNameAsync(name, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) =>
        _inner.GetQueuesAsync(after, maxCount, ct);

    /// <inheritdoc/>
    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) =>
        ControlsAfterAsync(_inner.SetConcurrencyKeyMaxAsync(key, max, ct), mayAdmit: true);

    /// <inheritdoc/>
    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) =>
        ControlsAfterAsync(_inner.SetRateLimitAsync(key, limit, ct), mayAdmit: true);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) => _inner.GetThrottlesAsync(ct);

    /// <inheritdoc/>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => _inner.AddAsync(jobId, index, value, ct);

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        _inner.RemoveAsync(jobId, index, value, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
        _inner.QueryAsync(index, value, page, ct);

    /// <inheritdoc/>
    public Task<long> CountAsync(string index, string value, CancellationToken ct) => _inner.CountAsync(index, value, ct);

    /// <summary>
    /// Stops the publishes, takes the subscriptions off and disposes the connection, then the inner store when this store
    /// owns it. Every part is disposed even when another fails; the failures are thrown afterwards. Every call after the
    /// first does nothing.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<Exception> failures = [];
        await DisposePartAsync(_publisher, failures).ConfigureAwait(false);
        await DisposePartAsync(_wakeups, failures).ConfigureAwait(false);
        await DisposePartAsync(_connection, failures).ConfigureAwait(false);
        if (_ownsInner)
        {
            switch (_inner)
            {
                case IAsyncDisposable asyncDisposable:
                    await DisposePartAsync(asyncDisposable, failures).ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    DisposePart(disposable, failures);
                    break;
            }
        }

        ThrowFailures(failures);
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<Exception> failures = [];
        DisposePart(_publisher, failures);
        DisposePart(_wakeups, failures);
        DisposePart(_connection, failures);
        if (_ownsInner)
        {
            switch (_inner)
            {
                case IDisposable disposable:
                    DisposePart(disposable, failures);
                    break;
                case IAsyncDisposable asyncDisposable:
#pragma warning disable VSTHRD002 // Dispose is synchronous, and a part may be only async-disposable.
                    DisposePartAsync(asyncDisposable, failures).AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                    break;
            }
        }

        ThrowFailures(failures);
    }

    private async Task<T> WakeAfterAsync<T>(Task<T> call, Func<T, bool> madeWork)
    {
        var result = await call.ConfigureAwait(false);
        if (madeWork(result))
        {
            _publisher.PublishWake();
        }

        return result;
    }

    private async Task<bool> ControlsAfterAsync(Task<bool> call, bool mayAdmit)
    {
        var changed = await call.ConfigureAwait(false);
        if (changed && mayAdmit)
        {
            _publisher.PublishControls();
        }

        return changed;
    }

    // A creation whose state is not reported may be Enqueued: an extra signal costs one claim that finds nothing.
    private static bool Enqueued(JobCreation? creation) =>
        creation is { Outcome: JobCreationOutcome.Created } && creation.State is null or JobState.Enqueued;

    private static bool AnyEnqueued(IEnumerable<JobInfo> jobs) => jobs.Any(static job => job.State == JobState.Enqueued);

    private static bool Released(ResolvedContinuations? resolved) => resolved is not null && AnyEnqueued(resolved.Jobs);

    private static bool Started(OccurrenceDecision decision) =>
        decision.Job is not null || decision.Cancellations.Any(static cancellation => Released(cancellation.Continuations));

    private static async ValueTask DisposePartAsync(IAsyncDisposable part, List<Exception> failures)
    {
        try
        {
            await part.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    private static void DisposePart(IDisposable part, List<Exception> failures)
    {
        try
        {
            part.Dispose();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    private static void ThrowFailures(List<Exception> failures)
    {
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("Disposing the Redis notification store failed in more than one of its parts.", failures);
        }
    }

    /// <summary>Starts a wait; one that throws at once is returned as a failed task, so the other wait still ends.</summary>
    private static Task StartAsync(Func<CancellationToken, Task> wait, CancellationToken ct)
    {
        try
        {
            return wait(ct);
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    /// <summary>Marks the failure of a wait whose outcome no one reads as observed.</summary>
    private static void Observe(Task wait) =>
        _ = wait.ContinueWith(
            static ended => _ = ended.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
