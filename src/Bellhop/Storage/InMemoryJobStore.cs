using System.Collections.Frozen;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using WaitingJob = (int Priority, long Order, Bellhop.Jobs.JobId Id);

namespace Bellhop.Storage;

/// <summary>
/// A deterministic job store held in process memory, for development and tests. Its contents last as long as the
/// instance, and it is shared only by the nodes given the same instance.
/// </summary>
/// <remarks>
/// <para>
/// Its clock is the <see cref="TimeProvider"/> it is given, so a fake provider decides all of its time. It starts no
/// timer and reads time only when a call needs it: only calls change its contents.
/// </para>
/// <para>
/// Deterministic: the same calls in the same order, with the provider at the same times, give the same results, job
/// ids and lease tokens included. Nothing depends on hash order, random numbers or the real clock.
/// </para>
/// <para>
/// Job ids and lease tokens are per-instance counters written as 19 digits. Index queries page ids in ordinal order,
/// which is the order the jobs were created in. It reports none of the optional <see cref="StoreCapabilities"/>.
/// </para>
/// <para>
/// Every call completes synchronously under one lock, so each is atomic and calls from several threads are safe.
/// </para>
/// </remarks>
public sealed class InMemoryJobStore : IJobStore
{
    private static readonly Comparer<JobId> ByValue =
        Comparer<JobId>.Create((x, y) => string.CompareOrdinal(x.Value, y.Value));

    // The highest priority first; among equal ones, the job that entered Enqueued first. Orders are unique.
    private static readonly Comparer<WaitingJob> ByClaimOrder =
        Comparer<WaitingJob>.Create((x, y) =>
        {
            var byPriority = y.Priority.CompareTo(x.Priority);
            return byPriority != 0 ? byPriority : x.Order.CompareTo(y.Order);
        });

    // The earliest due time first; ids break ties in creation order.
    private static readonly Comparer<(DateTimeOffset Due, JobId Id)> ByDueTime =
        Comparer<(DateTimeOffset Due, JobId Id)>.Create((x, y) =>
        {
            var byTime = x.Due.CompareTo(y.Due);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Id.Value, y.Id.Value);
        });

    // The earliest NextRunAt first; names break ties.
    private static readonly Comparer<(DateTimeOffset NextRunAt, string Name)> ByNextRunAt =
        Comparer<(DateTimeOffset NextRunAt, string Name)>.Create((x, y) =>
        {
            var byTime = x.NextRunAt.CompareTo(y.NextRunAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Name, y.Name);
        });

    private const int SchemaVersion = 1;

    private readonly object _gate = new();

    /// <summary>Never completes: what a wait for work on this store waits for.</summary>
    private readonly Task _noNotification = new TaskCompletionSource().Task;

    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<(string Index, string Value), SortedSet<JobId>> _index = [];
    private readonly Dictionary<JobId, StoredJob> _jobs = [];

    // Scheduled jobs by scheduledAt and failed jobs by retryAt: exactly the jobs promotion can move.
    private readonly SortedSet<(DateTimeOffset Due, JobId Id)> _due = new(ByDueTime);

    // Enqueued jobs by queue in claim order: exactly the jobs a claim can take.
    private readonly Dictionary<string, SortedSet<WaitingJob>> _enqueued = new(StringComparer.Ordinal);

    // Only the queues that are paused or limited.
    private readonly Dictionary<string, QueueSettings> _queues = new(StringComparer.Ordinal);

    // Unroutable jobs by name, oldest first: exactly the jobs a return can take.
    private readonly Dictionary<string, SortedSet<JobId>> _unroutable = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NodeRecord> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecurringJobRecord> _recurring = new(StringComparer.Ordinal);

    // Active recurring jobs by NextRunAt: exactly the ones a trigger can find due.
    private readonly SortedSet<(DateTimeOffset NextRunAt, string Name)> _recurringDue = new(ByNextRunAt);

    // The job that last took each unique key. It holds the key while its state is active, which is read at each lookup,
    // so no change of state has to update this.
    private readonly Dictionary<string, StoredJob> _keyTakers = new(StringComparer.Ordinal);

    // Every occurrence by recurring job name, in creation order. Keyed by name, so a removed job's occurrences still
    // count for one created again with its name.
    private readonly Dictionary<string, List<StoredOccurrence>> _occurrences = new(StringComparer.Ordinal);

    // The recurring jobs with a waiting occurrence: exactly the ones a waiting start can move.
    private readonly SortedSet<string> _waitingNames = new(StringComparer.Ordinal);

    // Batches written by tests until batches exist: whether each has succeeded. Members name their batch.
    private readonly Dictionary<string, bool> _batchSucceeded = new(StringComparer.Ordinal);

    // The outcome last recorded for each recurring job name, written by the occurrences themselves.
    private readonly Dictionary<string, RecurringJobOutcome> _lastOutcomes = new(StringComparer.Ordinal);

    // Every recorded miss of every recurring job name, by id.
    private readonly SortedList<long, RecurringMiss> _misses = [];

    // Every notification delivery by id.
    private readonly SortedList<long, NotificationDelivery> _deliveries = [];

    private NotificationLease? _notificationLease;
    private NotificationRuleSet? _notificationRules;
    private long _lastDeliveryId;
    private long _lastId;
    private long _lastOccurrenceId;
    private long _lastMissId;
    private long _lastLeaseToken;
    private long _lastEnqueueOrder;
    private long _lastRecurringVersion;
    private bool _maintenance;

    /// <summary>Creates an empty store.</summary>
    /// <param name="timeProvider">The store's clock.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is null.</exception>
    public InMemoryJobStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc/>
    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Now());
    }

    /// <inheritdoc/>
    /// <remarks>The in-memory store is created with the schema it expects, so it never needs a migration.</remarks>
    public Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new StoreSchema(SchemaVersion, SchemaVersion));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Applies nothing and so takes no lock: the in-memory store always has the expected schema, and only this process
    /// sees it.
    /// </remarks>
    public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<SchemaMigration>>([]);
    }

    /// <inheritdoc/>
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(StoreCapabilities.None);
    }

    /// <inheritdoc/>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            DateTimeOffset? scheduledAt = job.ScheduledAt;
            if (job.Delay is { } delay)
            {
                if ((delay > TimeSpan.Zero && delay > DateTimeOffset.MaxValue - now) ||
                    (delay < TimeSpan.Zero && delay < DateTimeOffset.MinValue - now))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(job), delay, $"The store's time {now:O} plus the delay is not a representable time.");
                }

                scheduledAt = now + delay;
            }

            if (job.UniqueKey is { } key && FindKeyHolder(key) is { } holder)
            {
                if (job.DuplicatePolicy != DuplicatePolicy.ReplaceSchedule || scheduledAt is not { } replacement ||
                    holder.State != JobState.Scheduled)
                {
                    return Task.FromResult(new JobCreation(holder.Id, JobCreationOutcome.Duplicate));
                }

                if (holder.ScheduledAt is { } previous)
                {
                    _due.Remove((previous, holder.Id));
                }

                holder.ScheduledAt = replacement;
                _due.Add((replacement, holder.Id));
                return Task.FromResult(new JobCreation(holder.Id, JobCreationOutcome.Rescheduled));
            }

            var state = scheduledAt > now ? JobState.Scheduled : JobState.Enqueued;
            var stored = Insert(job, state, now, scheduledAt, retryAt: null);
            stored.Record(null, state, now, node, JobTransitionReason.Created);
            return Task.FromResult(new JobCreation(stored.Id, JobCreationOutcome.Created));
        }
    }

    /// <inheritdoc/>
    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId)?.ToInfo());
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            var promoted = new List<JobId>();
            while (promoted.Count < maxCount && _due.Count > 0 && _due.Min.Due <= now)
            {
                var entry = _due.Min;
                _due.Remove(entry);
                var job = _jobs[entry.Id];
                var from = job.State;
                job.State = JobState.Enqueued;
                job.RetryAt = null;
                Enqueue(job, now);
                job.Record(from, JobState.Enqueued, now, node, JobTransitionReason.Promoted);
                promoted.Add(entry.Id);
            }

            return Task.FromResult<IReadOnlyList<JobId>>(promoted);
        }
    }

    /// <inheritdoc/>
    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_maintenance)
            {
                return Task.FromResult<ClaimedJob?>(null);
            }

            foreach (var queue in claim.Queues)
            {
                if (!_enqueued.TryGetValue(queue, out var waiting) || !AdmitsClaim(queue))
                {
                    continue;
                }

                var entry = waiting.FirstOrDefault(candidate => claim.Names.Contains(_jobs[candidate.Id].Name));
                if (entry.Id is null)
                {
                    continue;
                }

                return Task.FromResult<ClaimedJob?>(Claim(waiting, entry, claim.Node, claim.LeaseDuration));
            }

            return Task.FromResult<ClaimedJob?>(null);
        }
    }

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job)
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            var renewed = Later(Now(), leaseDuration);
            if (job.LeaseExpiresAt > renewed)
            {
                renewed = job.LeaseExpiresAt.Value;
            }

            job.LeaseExpiresAt = renewed;
            return Task.FromResult<DateTimeOffset?>(renewed);
        }
    }

    /// <inheritdoc/>
    public Task<bool> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var stored = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job)
            {
                return Task.FromResult(false);
            }

            job.State = JobState.Succeeded;
            job.Parameters = stored ?? job.Parameters;
            job.LeaseOwner = null;
            job.LeaseToken = null;
            job.LeaseExpiresAt = null;
            job.Record(JobState.Processing, JobState.Succeeded, Now(), node, JobTransitionReason.Succeeded);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentNullException.ThrowIfNull(failure);
        if (retryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryDelay), retryDelay, "A retry delay must not be negative.");
        }

        if (reason is not (JobTransitionReason.Failed or JobTransitionReason.AttemptsExhausted or JobTransitionReason.RetryDeclined
            or JobTransitionReason.PermanentFailure or JobTransitionReason.Timeout or JobTransitionReason.InlineFailure))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not one that ends a failed attempt.");
        }

        var stored = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job ||
                (job.CancellationRequested && (retryDelay is not null || reason == JobTransitionReason.Timeout)))
            {
                return Task.FromResult(false);
            }

            var now = Now();
            var retryAt = retryDelay is { } delay ? Later(now, delay, "the retry delay") : (DateTimeOffset?)null;
            var state = retryAt is null ? JobState.DeadLettered : JobState.Failed;
            job.State = state;
            job.RetryAt = retryAt;
            job.Parameters = stored ?? job.Parameters;
            job.LeaseOwner = null;
            job.LeaseToken = null;
            job.LeaseExpiresAt = null;
            if (retryAt is { } due)
            {
                _due.Add((due, job.Id));
            }

            job.Record(JobState.Processing, state, now, node, reason, failure);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobTransition>?>(_jobs.GetValueOrDefault(jobId)?.History.ToArray());
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobInfo>> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();

            // Scanned, not kept: renewals move leases all the time, and a scan cannot leave an index behind.
            var expired = _jobs.Values
                .Where(job => job.State == JobState.Processing && job.LeaseExpiresAt < now)
                .OrderBy(job => job.LeaseExpiresAt)
                .ThenBy(job => job.Id, ByValue)
                .Take(maxCount)
                .ToList();

            var recovered = new List<JobInfo>(expired.Count);
            foreach (var job in expired)
            {
                var state = job.Attempt >= job.MaxAttempts ? JobState.DeadLettered
                    : job.CancellationRequested ? JobState.Cancelled
                    : JobState.Enqueued;
                job.State = state;
                job.LeaseOwner = null;
                job.LeaseToken = null;
                job.LeaseExpiresAt = null;
                if (state == JobState.Enqueued)
                {
                    Enqueue(job, now);
                }

                job.Record(JobState.Processing, state, now, node, JobTransitionReason.Interrupted);
                recovered.Add(job.ToInfo());
            }

            return Task.FromResult<IReadOnlyList<JobInfo>>(recovered);
        }
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (FindHeld(jobId, leaseToken) is not { CancellationRequested: false } job)
            {
                return Task.FromResult(false);
            }

            var now = Now();
            job.State = JobState.Enqueued;
            job.Attempt--;
            job.LeaseOwner = null;
            job.LeaseToken = null;
            job.LeaseExpiresAt = null;
            Enqueue(job, now);
            job.Record(JobState.Processing, JobState.Enqueued, now, node, JobTransitionReason.Shutdown);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<JobCancellation?>(_jobs.GetValueOrDefault(jobId) is { } job
                ? Cancel(job, Now(), node, JobTransitionReason.Cancelled)
                : null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobId>>(
                _jobs.Values
                    .Where(job => job is { State: JobState.Processing, CancellationRequested: true } &&
                        string.Equals(job.LeaseOwner, node, StringComparison.Ordinal))
                    .Select(job => job.Id)
                    .Order(ByValue)
                    .ToList());
        }
    }

    /// <inheritdoc/>
    public Task<bool> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var stored = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (FindHeld(jobId, leaseToken) is not { CancellationRequested: true } job)
            {
                return Task.FromResult(false);
            }

            job.State = JobState.Cancelled;
            job.Parameters = stored ?? job.Parameters;
            job.LeaseOwner = null;
            job.LeaseToken = null;
            job.LeaseExpiresAt = null;
            job.Record(JobState.Processing, JobState.Cancelled, Now(), node, JobTransitionReason.Cancelled, failure);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        if (!Enum.IsDefined(detachment))
        {
            throw new ArgumentOutOfRangeException(nameof(detachment), detachment, "The reason is not a defined value.");
        }

        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job || !job.ClaimsByToken.TryGetValue(leaseToken, out var index))
            {
                return Task.FromResult(false);
            }

            if (job.History[index] is { Detachment: null } claim)
            {
                job.History[index] = new JobTransition
                {
                    From = claim.From,
                    To = claim.To,
                    At = claim.At,
                    Node = claim.Node,
                    Reason = claim.Reason,
                    Failure = claim.Failure,
                    Detachment = detachment,
                };
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        JobRequeue.RequireFinished(requiredState, nameof(requiredState));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return Task.FromResult<JobRequeue?>(null);
            }

            var previous = job.State;
            if (requiredState is { } required ? previous != required : !JobRequeue.IsFinished(previous))
            {
                return Task.FromResult<JobRequeue?>(new JobRequeue(job.ToInfo(), previous, JobRequeueOutcome.StateRefused));
            }

            // A finished job holds no key, so a holder found is always another job.
            if (job.UniqueKey is { } key && FindKeyHolder(key) is { } holder)
            {
                return Task.FromResult<JobRequeue?>(new JobRequeue(job.ToInfo(), previous, JobRequeueOutcome.KeyHeld, holder.Id));
            }

            var now = Now();
            job.State = JobState.Enqueued;
            job.Attempt = 0;
            job.CancellationRequested = false;
            job.RetryAt = null;
            Enqueue(job, now);
            if (job.UniqueKey is { } taken)
            {
                _keyTakers[taken] = job;
            }

            job.Record(previous, JobState.Enqueued, now, node, JobTransitionReason.Requeued);
            return Task.FromResult<JobRequeue?>(new JobRequeue(job.ToInfo(), previous, JobRequeueOutcome.Requeued));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store scans its jobs for each page.</remarks>
    public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var tagged = query.Tag is { } tag ? _index.GetValueOrDefault((IJobIndex.TagIndex, tag)) : null;
            if (query.Tag is not null && tagged is null)
            {
                return Task.FromResult<IReadOnlyList<JobId>>([]);
            }

            return Task.FromResult<IReadOnlyList<JobId>>(
                _jobs.Values
                    .Where(job => job.State == JobState.DeadLettered
                        && (page.After is not { } after || ByValue.Compare(job.Id, after) > 0)
                        && (query.Names?.Contains(job.Name, StringComparer.Ordinal) ?? true)
                        && (query.Queue is null || string.Equals(job.Queue, query.Queue, StringComparison.Ordinal))
                        && (tagged?.Contains(job.Id) ?? true)
                        && IsInRange(job.EnteredStateAt, query.DeadLetteredFrom, query.DeadLetteredBefore))
                    .Select(job => job.Id)
                    .Order(ByValue)
                    .Take(page.Size)
                    .ToList());
        }
    }

    /// <inheritdoc/>
    public Task<JobInfo?> DeleteJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return Task.FromResult<JobInfo?>(null);
            }

            var found = job.ToInfo();
            if (job.State != JobState.Processing)
            {
                Remove([job]);
            }

            return Task.FromResult<JobInfo?>(found);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct)
    {
        RequireQueue(queue);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var current = _queues.GetValueOrDefault(queue);
            if ((current?.IsPaused ?? false) == paused)
            {
                return Task.FromResult(false);
            }

            SetQueue(queue, paused, current?.ConcurrencyLimit);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct)
    {
        RequireQueue(queue);
        if (limit is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(limit));
        }

        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var current = _queues.GetValueOrDefault(queue);
            if (current?.ConcurrencyLimit == limit)
            {
                return Task.FromResult(false);
            }

            SetQueue(queue, current?.IsPaused ?? false, limit);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_maintenance == maintenanceOn)
            {
                return Task.FromResult(false);
            }

            _maintenance = maintenanceOn;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(new ProcessingControls
            {
                MaintenanceOn = _maintenance,
                Queues = _queues.Values.OrderBy(q => q.Name, StringComparer.Ordinal).ToArray(),
            });
        }
    }

    /// <inheritdoc/>
    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _nodes[heartbeat.Node] = new NodeRecord
            {
                Node = heartbeat.Node,
                Names = heartbeat.Names,
                RecurringJobs = heartbeat.RecurringJobs,
                LastHeartbeatAt = Now(),
            };
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store returns the oldest jobs first.</remarks>
    public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            var returned = heartbeat.Names
                .Where(_unroutable.ContainsKey)
                .SelectMany(name => _unroutable[name].Take(maxCount))
                .Order(ByValue)
                .Take(maxCount)
                .ToList();
            foreach (var id in returned)
            {
                var job = _jobs[id];
                RemoveUnroutable(job);
                job.State = JobState.Enqueued;
                Enqueue(job, now);
                job.Record(JobState.Unroutable, JobState.Enqueued, now, heartbeat.Node, JobTransitionReason.HandlerRegistered);
            }

            return Task.FromResult<IReadOnlyList<JobId>>(returned);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
        TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(unroutableAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nodeLostAfter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            var routable = _nodes.Values
                .Where(record => record.IsAliveAt(now, nodeLostAfter))
                .SelectMany(record => record.Names)
                .ToHashSet(StringComparer.Ordinal);

            var marked = _enqueued.Values
                .SelectMany(waiting => waiting)
                .Select(entry => (Entry: entry, Job: _jobs[entry.Id]))
                .Where(waiting => now - waiting.Job.EnqueuedAt > unroutableAfter && !routable.Contains(waiting.Job.Name))
                .OrderBy(waiting => waiting.Job.EnqueuedAt)
                .ThenBy(waiting => waiting.Job.Id, ByValue)
                .Take(maxCount)
                .ToList();

            var infos = new List<JobInfo>(marked.Count);
            foreach (var (entry, job) in marked)
            {
                RemoveEnqueued(job.Queue, _enqueued[job.Queue], entry);
                job.State = JobState.Unroutable;
                AddUnroutable(job);
                job.Record(JobState.Enqueued, JobState.Unroutable, now, node, JobTransitionReason.Unroutable);
                infos.Add(job.ToInfo());
            }

            return Task.FromResult<IReadOnlyList<JobInfo>>(infos);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<NodeRecord>>(
                _nodes.Values.OrderBy(record => record.Node, StringComparer.Ordinal).ToList());
        }
    }

    /// <inheritdoc/>
    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_maintenance)
            {
                return Task.FromResult(TimeSpan.Zero);
            }

            var now = Now();
            var lag = TimeSpan.Zero;
            foreach (var (queue, waiting) in _enqueued)
            {
                if (_queues.TryGetValue(queue, out var settings) && settings.IsPaused)
                {
                    continue;
                }

                // Claim order puts priority first, so the longest wait can be anywhere in the queue.
                foreach (var entry in waiting)
                {
                    var wait = now - _jobs[entry.Id].EnqueuedAt;
                    if (wait > lag)
                    {
                        lag = wait;
                    }
                }
            }

            return Task.FromResult(lag);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RecurringJobRecord>>(
                _recurring.Values.OrderBy(job => job.Name, StringComparer.Ordinal).ToList());
        }
    }

    /// <inheritdoc/>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_recurring.ContainsKey(job.Name))
            {
                return Task.FromResult(false);
            }

            StoreRecurring(job);

            // A trigger now that landed after the name's removal may have left an occurrence waiting; it belongs to the
            // removed job, not to this one.
            SkipWaiting(job.Name, RecurringOccurrenceSkipReason.Removed, Now(), skipped: null);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(Decide(occurrence, Now(), node));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store goes through the recurring jobs with a waiting occurrence in name order.</remarks>
    public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            var decisions = new List<OccurrenceDecision>();
            foreach (var name in _waitingNames.ToList())
            {
                if (decisions.Count == maxCount)
                {
                    break;
                }

                if (!_recurring.ContainsKey(name))
                {
                    SkipWaiting(name, RecurringOccurrenceSkipReason.Removed, now, decisions, maxCount);
                    continue;
                }

                var all = _occurrences[name];
                var first = all.FindIndex(o => o.State == RecurringOccurrenceState.Waiting);
                var earlier = all.GetRange(0, first);
                if (earlier.Exists(IsInTheWay))
                {
                    continue;
                }

                var waiting = all[first];
                var cancellations = new List<JobCancellation>();
                var started = Start(waiting, earlier, now, node, cancellations);
                if (!all.Exists(o => o.State == RecurringOccurrenceState.Waiting))
                {
                    _waitingNames.Remove(name);
                }

                decisions.Add(new OccurrenceDecision(waiting.ToRecord(), started, cancellations));
            }

            return Task.FromResult<IReadOnlyList<OccurrenceDecision>>(decisions);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RecurringOccurrence>>(
                _occurrences.TryGetValue(recurringJobName, out var occurrences)
                    ? occurrences.Select(o => o.ToRecord()).ToList()
                    : []);
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store scans its jobs for each call, and removes the expired ones in ascending id order.</remarks>
    public Task<IReadOnlyList<JobInfo>> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            var expired = _jobs.Values
                .Where(job => job.State switch
                    {
                        JobState.Succeeded => now - job.EnteredStateAt > succeededRetention,
                        JobState.Cancelled => now - job.EnteredStateAt > cancelledRetention,
                        JobState.DeadLettered => now - job.EnteredStateAt > deadLetteredRetention,
                        _ => false,
                    }
                    && !(job.BatchId is { } batch && !_batchSucceeded[batch]))
                .OrderBy(job => job.Id, ByValue)
                .Take(maxCount)
                .ToList();
            var removed = expired.ConvertAll(job => job.ToInfo());
            Remove(expired);
            return Task.FromResult<IReadOnlyList<JobInfo>>(removed);
        }
    }

    /// <inheritdoc/>
    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_lastOutcomes.GetValueOrDefault(recurringJobName));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            return Task.FromResult<IReadOnlyList<RecurringJobRecord>>(
                _recurringDue
                    .TakeWhile(entry => entry.NextRunAt <= now)
                    .Take(maxCount)
                    .Select(entry => _recurring[entry.Name])
                    .ToList());
        }
    }

    /// <inheritdoc/>
    public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        JobTransition.RequireNode(node, nameof(node));
        if (write.Replacement is { } replacement)
        {
            RecurringJobRecord.Validate(replacement, nameof(write));
        }

        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            var read = write.Read;
            if (!_recurring.TryGetValue(read.Name, out var stored) || stored.Version != read.Version ||
                now >= write.LandsBefore || (write.IsTrigger && (_maintenance || read.NextRunAt > now)))
            {
                return Task.FromResult<RecurringJobWriteResult?>(null);
            }

            // Nothing below throws, as every argument was checked before the lock: the write is all or nothing.
            RemoveRecurring(stored);
            var written = write.Replacement is null ? null : StoreRecurring(write.Replacement);
            if (StopReason(stored, write.Replacement) is { } reason)
            {
                SkipWaiting(stored.Name, reason, now, skipped: null);
            }

            var decisions = write.Occurrences.Select(occurrence => Decide(occurrence, now, node)).ToList();
            RecurringMiss? miss = null;
            if (write.Missed is { } missed)
            {
                miss = new RecurringMiss
                {
                    Id = ++_lastMissId,
                    RecurringJobName = read.Name,
                    FirstMissed = missed.First,
                    LastMissed = missed.Last,
                    MissedCount = missed.Count,
                    Occurrences = decisions.Take(missed.CatchUpOccurrences).Select(d => d.Occurrence).ToArray(),
                    DroppedCount = missed.Dropped,
                    DroppedBy = missed.DroppedBy,
                    RecordedAt = now,
                };
                _misses.Add(miss.Id, miss);
            }

            return Task.FromResult<RecurringJobWriteResult?>(new RecurringJobWriteResult(written, decisions, miss));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RecurringMiss>>(
                _misses.Values.SkipWhile(miss => miss.Id <= after).Take(maxCount).ToList());
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store removes the oldest records first.</remarks>
    public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();

            // Ids follow the store's clock only while it does not go back, so every record is checked.
            var expired = _misses.Values.Where(miss => now - miss.RecordedAt > retention).Take(maxCount).Select(miss => miss.Id).ToList();
            foreach (var id in expired)
            {
                _misses.Remove(id);
            }

            return Task.FromResult(expired.Count);
        }
    }

    /// <inheritdoc/>
    public Task<ClaimedJob?> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_maintenance || _jobs.GetValueOrDefault(jobId) is not { State: JobState.Enqueued } job || !AdmitsClaim(job.Queue))
            {
                return Task.FromResult<ClaimedJob?>(null);
            }

            return Task.FromResult<ClaimedJob?>(Claim(_enqueued[job.Queue], (job.Priority, job.EnqueueOrder, job.Id), node, leaseDuration));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, long>>(_enqueued
                .Where(queue => queue.Value.Count > 0)
                .ToDictionary(queue => queue.Key, queue => (long)queue.Value.Count, StringComparer.Ordinal));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store pushes no notifications, so the wait ends only when <paramref name="ct"/> is cancelled.</remarks>
    public Task WaitForWorkAsync(CancellationToken ct) => _noNotification.WaitAsync(ct);

    /// <inheritdoc/>
    public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();

            // A window reaching before the earliest representable time holds the whole history.
            var since = window < now - DateTimeOffset.MinValue ? now - window : DateTimeOffset.MinValue;
            var byState = Enum.GetValues<JobState>().ToDictionary(static state => state, static _ => 0L);
            long succeeded = 0;
            long failedAttempts = 0;
            foreach (var job in _jobs.Values)
            {
                byState[job.State]++;
                foreach (var transition in job.History)
                {
                    if (transition.At <= since || transition.At > now)
                    {
                        continue;
                    }

                    if (transition.To == JobState.Succeeded)
                    {
                        succeeded++;
                    }

                    if (JobCounts.FailedAttemptReasons.Contains(transition.Reason))
                    {
                        failedAttempts++;
                    }
                }
            }

            return Task.FromResult(new JobCounts(now, window, byState, succeeded, failedAttempts));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store scans its jobs for each page.</remarks>
    public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var tagged = query.Tag is { } tag ? _index.GetValueOrDefault((IJobIndex.TagIndex, tag)) : null;
            var correlated = query.CorrelationId is { } correlationId
                ? _index.GetValueOrDefault((IJobIndex.CorrelationIdIndex, correlationId))
                : null;
            if ((query.Tag is not null && tagged is null) || (query.CorrelationId is not null && correlated is null))
            {
                return Task.FromResult<IReadOnlyList<JobSummary>>([]);
            }

            return Task.FromResult<IReadOnlyList<JobSummary>>(
                _jobs.Values
                    .Where(job => (page.After is not { } after || ByValue.Compare(job.Id, after) < 0)
                        && (query.State is not { } state || job.State == state)
                        && (query.Names?.Contains(job.Name, StringComparer.Ordinal) ?? true)
                        && (query.Queue is null || string.Equals(job.Queue, query.Queue, StringComparison.Ordinal))
                        && (tagged?.Contains(job.Id) ?? true)
                        && (correlated?.Contains(job.Id) ?? true)
                        && (query.ParentId is null || query.ParentId == job.ParentId)
                        && IsInRange(job.CreatedAt, query.CreatedFrom, query.CreatedBefore))
                    .OrderByDescending(job => job.Id, ByValue)
                    .Take(page.Size)
                    .Select(job => job.ToSummary())
                    .ToList());
        }
    }

    /// <inheritdoc/>
    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            if (HeldNotificationLease(now) is not null)
            {
                return Task.FromResult<NotificationLease?>(null);
            }

            var token = (++_lastLeaseToken).ToString("D19", CultureInfo.InvariantCulture);
            _notificationLease = new NotificationLease(token, node, Later(now, leaseDuration));
            return Task.FromResult<NotificationLease?>(_notificationLease);
        }
    }

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            var renewed = Later(now, leaseDuration);
            _notificationLease = held with { ExpiresAt = renewed > held.ExpiresAt ? renewed : held.ExpiresAt };
            return Task.FromResult<DateTimeOffset?>(_notificationLease.ExpiresAt);
        }
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!string.Equals(_notificationLease?.Token, leaseToken, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _notificationLease = null;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(HeldNotificationLease(Now()));
        }
    }

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        PublishedNotificationRule.ValidateAll(rules, nameof(rules));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult(false);
            }

            _notificationRules = new NotificationRuleSet(held.Node, now, [.. rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal)]);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_notificationRules);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct)
    {
        NewNotificationDelivery.Validate(delivery, nameof(delivery));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult<NotificationDelivery?>(null);
            }

            var created = new NotificationDelivery
            {
                Id = ++_lastDeliveryId,
                Rule = delivery.Rule,
                Subject = delivery.Subject,
                State = delivery.State,
                IsTest = delivery.IsTest,
                IsDigest = delivery.IsDigest,
                CreatedAt = now,
                UpdatedAt = now,
                Node = held.Node,
            };
            _deliveries.Add(created.Id, created);
            return Task.FromResult<NotificationDelivery?>(created);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        NotificationDeliveryUpdate.Validate(update, nameof(update));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held
                || _deliveries.GetValueOrDefault(update.Id) is not { State: NotificationDeliveryState.Pending } pending)
            {
                return Task.FromResult<NotificationDelivery?>(null);
            }

            var written = pending with { State = update.State, Attempts = update.Attempts, UpdatedAt = now, Node = held.Node };
            _deliveries[written.Id] = written;
            return Task.FromResult<NotificationDelivery?>(written);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<NotificationDelivery>>(
                [.. _deliveries.Values.Where(d => d.Id > after).Take(maxCount)]);
        }
    }

    /// <summary>Every stored job, in the order the jobs were created, for the test harness's assertions.</summary>
    internal IReadOnlyList<JobInfo> ListJobs()
    {
        lock (_gate)
        {
            return _jobs.Values.OrderBy(job => job.Id.Value, StringComparer.Ordinal).Select(job => job.ToInfo()).ToList();
        }
    }

    /// <summary>How many jobs are enqueued, for the test harness's run limit.</summary>
    internal int CountEnqueuedJobs()
    {
        lock (_gate)
        {
            return _enqueued.Values.Sum(waiting => waiting.Count);
        }
    }

    /// <summary>The queues that hold an enqueued job, in ordinal order, which is the order the test harness drains them in.</summary>
    internal IReadOnlyList<string> ListQueuesWithEnqueuedJobs()
    {
        lock (_gate)
        {
            return _enqueued.Keys.Order(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// The earliest time after <paramref name="after"/> at which something becomes due: a scheduled job's scheduledAt, a
    /// failed job's retryAt or an active recurring job's NextRunAt; null when nothing waits for a later time. The test
    /// harness moves its clock from one to the next.
    /// </summary>
    internal DateTimeOffset? FindNextDueTime(DateTimeOffset after)
    {
        lock (_gate)
        {
            // In due order, so the scans stop at the first later entry; earlier ones are due already.
            var job = _due.Select(entry => (DateTimeOffset?)entry.Due).FirstOrDefault(due => due > after);
            var recurring = _recurringDue.Select(entry => (DateTimeOffset?)entry.NextRunAt).FirstOrDefault(due => due > after);
            return job is null || (recurring is not null && recurring < job) ? recurring : job;
        }
    }

    /// <summary>
    /// The names of the active recurring jobs whose NextRunAt has come by <paramref name="asOf"/>, earliest first,
    /// read from the NextRunAt index rather than from every definition.
    /// </summary>
    internal IReadOnlyList<string> FindDueRecurringJobs(DateTimeOffset asOf)
    {
        lock (_gate)
        {
            return _recurringDue
                .TakeWhile(entry => entry.NextRunAt <= asOf)
                .Select(entry => entry.Name)
                .ToList();
        }
    }

    /// <summary>
    /// Writes a job in any state directly, for tests that need a state no operation produces yet, such as a failed job
    /// waiting for its retry, an awaiting job, or a job left with the attempt and lease token of an earlier run.
    /// Scheduled and failed jobs become due at <paramref name="scheduledAt"/> and <paramref name="retryAt"/>. A job in
    /// an active state holds its unique key, as a created one does. No transition is recorded.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The job would be active with a unique key that an active job already holds, a state no store may reach.
    /// </exception>
    internal JobId InsertForTest(
        NewJob job,
        JobState state,
        DateTimeOffset? scheduledAt = null,
        DateTimeOffset? retryAt = null,
        int attempt = 0,
        string? leaseToken = null,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        var copied = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        lock (_gate)
        {
            if (HoldsKey(state) && job.UniqueKey is { } key && FindKeyHolder(key) is { } holder)
            {
                throw new InvalidOperationException(
                    $"The active job {holder.Id} already holds the job's unique key, so a second active job cannot hold it.");
            }

            var stored = Insert(job, state, Now(), scheduledAt?.ToUniversalTime(), retryAt?.ToUniversalTime());
            stored.Attempt = attempt;
            stored.LeaseToken = leaseToken;
            stored.Parameters = copied ?? stored.Parameters;
            return stored.Id;
        }
    }

    /// <summary>
    /// Removes a job directly, in any state, Processing included, with everything <see cref="DeleteJobAsync"/> removes,
    /// for tests that need a job that is no longer stored while a run still holds it. No transition is recorded.
    /// </summary>
    /// <returns>True when the job was stored.</returns>
    internal bool RemoveForTest(JobId jobId)
    {
        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return false;
            }

            Remove([job]);
            return true;
        }
    }

    /// <summary>
    /// Stores a captured log line on a job directly, for tests of what removing a job removes until log capture
    /// exists. Lines are kept on the job, so they go when it goes.
    /// </summary>
    /// <returns>True when the job is stored and the line was added.</returns>
    internal bool AddLogLineForTest(JobId jobId, string line)
    {
        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return false;
            }

            job.LogLines.Add(line);
            return true;
        }
    }

    /// <summary>
    /// Writes a batch record with its member jobs directly, for tests of retention until batches exist: retention never
    /// removes a member of a batch that has not succeeded (one that is open or completed), and removes a member of a
    /// succeeded batch as any other job. Calling it again for a batch sets its state anew and adds the members given.
    /// </summary>
    /// <exception cref="InvalidOperationException">A member is not stored, or is already a member of another batch.</exception>
    internal void SetBatchForTest(string batchId, bool succeeded, IReadOnlyList<JobId> members)
    {
        ArgumentNullException.ThrowIfNull(batchId);
        ArgumentNullException.ThrowIfNull(members);
        lock (_gate)
        {
            var jobs = members.Select(id => _jobs.GetValueOrDefault(id)
                ?? throw new InvalidOperationException($"The store has no job {id} to make a member of batch {batchId}.")).ToList();
            if (jobs.Find(job => job.BatchId is { } other && other != batchId) is { } elsewhere)
            {
                throw new InvalidOperationException($"Job {elsewhere.Id} is already a member of batch {elsewhere.BatchId}.");
            }

            _batchSucceeded[batchId] = succeeded;
            jobs.ForEach(job => job.BatchId = batchId);
        }
    }

    /// <summary>Reads a job's captured log lines, oldest first, for tests; null when the store has no job with that id.</summary>
    internal IReadOnlyList<string>? GetLogLinesForTest(JobId jobId)
    {
        lock (_gate)
        {
            return _jobs.GetValueOrDefault(jobId)?.LogLines.ToArray();
        }
    }

    /// <inheritdoc/>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_index.TryGetValue((index, value), out var jobs))
            {
                jobs = new SortedSet<JobId>(ByValue);
                _index.Add((index, value), jobs);
            }

            return Task.FromResult(jobs.Add(jobId));
        }
    }

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_index.TryGetValue((index, value), out var jobs) || !jobs.Remove(jobId))
            {
                return Task.FromResult(false);
            }

            if (jobs.Count == 0)
            {
                _index.Remove((index, value));
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_index.TryGetValue((index, value), out var jobs))
            {
                return Task.FromResult<IReadOnlyList<JobId>>([]);
            }

            IEnumerable<JobId> following = jobs;
            if (page.After is { } after)
            {
                // GetViewBetween is inclusive and throws when its bounds are reversed.
                following = ByValue.Compare(after, jobs.Max!) >= 0
                    ? []
                    : jobs.GetViewBetween(after, jobs.Max!).SkipWhile(id => ByValue.Compare(id, after) == 0);
            }

            return Task.FromResult<IReadOnlyList<JobId>>(following.Take(page.Size).ToList());
        }
    }

    /// <inheritdoc/>
    public Task<long> CountAsync(string index, string value, CancellationToken ct)
    {
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_index.TryGetValue((index, value), out var jobs) ? (long)jobs.Count : 0L);
        }
    }

    private DateTimeOffset Now() => _timeProvider.GetUtcNow().ToUniversalTime();

    private RecurringJobRecord StoreRecurring(RecurringJobRecord job)
    {
        var stored = job with { NextRunAt = job.NextRunAt?.ToUniversalTime(), Version = ++_lastRecurringVersion };
        _recurring[stored.Name] = stored;
        if (stored is { State: RecurringJobState.Active, NextRunAt: { } nextRunAt })
        {
            _recurringDue.Add((nextRunAt, stored.Name));
        }

        return stored;
    }

    private void RemoveRecurring(RecurringJobRecord stored)
    {
        _recurring.Remove(stored.Name);
        if (stored is { State: RecurringJobState.Active, NextRunAt: { } nextRunAt })
        {
            _recurringDue.Remove((nextRunAt, stored.Name));
        }
    }

    /// <summary>Why a write from <paramref name="stored"/> to <paramref name="replacement"/> stops the job; null when it does not.</summary>
    private static RecurringOccurrenceSkipReason? StopReason(RecurringJobRecord stored, RecurringJobRecord? replacement) =>
        replacement switch
        {
            null => RecurringOccurrenceSkipReason.Removed,
            { State: RecurringJobState.Orphaned } when stored.State != RecurringJobState.Orphaned => RecurringOccurrenceSkipReason.Orphaned,
            { State: RecurringJobState.Paused } when stored.State == RecurringJobState.Active => RecurringOccurrenceSkipReason.Paused,
            _ => null,
        };

    /// <summary>
    /// Skips the waiting occurrences of <paramref name="name"/>, oldest first, adding each to <paramref name="skipped"/>
    /// when given, until it holds <paramref name="maxCount"/>.
    /// </summary>
    private void SkipWaiting(
        string name, RecurringOccurrenceSkipReason reason, DateTimeOffset now, List<OccurrenceDecision>? skipped, int maxCount = int.MaxValue)
    {
        if (!_waitingNames.Contains(name))
        {
            return;
        }

        foreach (var waiting in _occurrences[name].Where(o => o.State == RecurringOccurrenceState.Waiting))
        {
            if (skipped?.Count == maxCount)
            {
                return;
            }

            waiting.Skip(reason, now);
            skipped?.Add(new OccurrenceDecision(waiting.ToRecord(), job: null, cancellations: []));
        }

        _waitingNames.Remove(name);
    }

    /// <summary>
    /// Cancels a job as <see cref="CancelJobAsync"/> does: at once unless it is processing, when its cancellation is
    /// requested instead; a finished job is left as it is.
    /// </summary>
    private JobCancellation Cancel(StoredJob job, DateTimeOffset now, string node, JobTransitionReason reason)
    {
        var previous = job.State;
        var changed = true;
        switch (job.State)
        {
            case JobState.Processing:
                changed = !job.CancellationRequested;
                job.CancellationRequested = true;
                break;
            case JobState.Scheduled or JobState.Enqueued or JobState.Awaiting or JobState.Failed or JobState.Unroutable:
                RemoveFromQueues(job);
                job.State = JobState.Cancelled;
                job.RetryAt = null;
                job.Record(previous, JobState.Cancelled, now, node, reason);
                break;
            default:
                changed = false;
                break;
        }

        return new JobCancellation(job.ToInfo(), previous, changed);
    }

    /// <summary>
    /// Whether an occurrence holds back a later one: it waits, or its job is unfinished. A job no longer stored, or
    /// Unroutable, holds nothing back.
    /// </summary>
    private bool IsInTheWay(StoredOccurrence occurrence) =>
        occurrence.State == RecurringOccurrenceState.Waiting ||
        (occurrence.JobId is { } id && _jobs.GetValueOrDefault(id) is { } job && IsUnfinished(job.State));

    /// <summary>Whether a job in the state is unfinished for overlap: every state but Succeeded, DeadLettered, Cancelled and Unroutable.</summary>
    private static bool IsUnfinished(JobState state) =>
        state is not (JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled or JobState.Unroutable);

    /// <summary>
    /// Creates the occurrence and decides it by its overlap policy against the earlier occurrences of its name, in the
    /// caller's write.
    /// </summary>
    private OccurrenceDecision Decide(NewOccurrence occurrence, DateTimeOffset now, string node)
    {
        var name = occurrence.RecurringJobName;
        if (!_occurrences.TryGetValue(name, out var earlier))
        {
            earlier = [];
            _occurrences.Add(name, earlier);
        }

        var created = new StoredOccurrence(++_lastOccurrenceId, name, occurrence.ScheduledFor ?? now, occurrence.Job, _lastOutcomes);
        var inTheWay = earlier.Where(IsInTheWay).ToList();
        var cancellations = new List<JobCancellation>();
        JobInfo? started = null;
        if (inTheWay.Count == 0 || occurrence.OverlapPolicy is OverlapPolicy.Allow or OverlapPolicy.CancelPrevious)
        {
            if (occurrence.OverlapPolicy == OverlapPolicy.CancelPrevious)
            {
                // A waiting occurrence in the way has no job to cancel.
                foreach (var previous in inTheWay.Where(o => o.JobId is not null))
                {
                    cancellations.Add(Cancel(_jobs[previous.JobId!], now, node, JobTransitionReason.Cancelled));
                }
            }

            started = Start(created, earlier, now, node, cancellations);
        }
        else if (occurrence.OverlapPolicy == OverlapPolicy.Queue &&
            earlier.Count(o => o.State == RecurringOccurrenceState.Waiting) < occurrence.MaxQueuedOccurrences)
        {
            created.State = RecurringOccurrenceState.Waiting;
            _waitingNames.Add(name);
        }
        else
        {
            created.Skip(
                occurrence.OverlapPolicy == OverlapPolicy.Queue ? RecurringOccurrenceSkipReason.QueueFull : RecurringOccurrenceSkipReason.Overlap,
                now);
        }

        earlier.Add(created);
        return new OccurrenceDecision(created.ToRecord(), started, cancellations);
    }

    /// <summary>
    /// Enqueues the occurrence's job, records the occurrence as started, and supersedes the Unroutable jobs of the
    /// occurrences created before it, all in the caller's write.
    /// </summary>
    private JobInfo Start(
        StoredOccurrence occurrence, List<StoredOccurrence> earlier, DateTimeOffset now, string node, List<JobCancellation> cancellations)
    {
        var job = Insert(occurrence.TakeJob(), JobState.Enqueued, now, scheduledAt: null, retryAt: null);
        job.Occurrence = occurrence;
        job.Record(null, JobState.Enqueued, now, node, JobTransitionReason.Created);
        occurrence.State = RecurringOccurrenceState.Started;
        occurrence.JobId = job.Id;
        foreach (var previous in earlier)
        {
            if (previous.JobId is { } id && _jobs.GetValueOrDefault(id) is { State: JobState.Unroutable } unroutable)
            {
                cancellations.Add(Cancel(unroutable, now, node, JobTransitionReason.Superseded));
            }
        }

        return job.ToInfo();
    }

    /// <summary>The notification lease while it is unexpired at <paramref name="now"/>, and held under the token when one is given.</summary>
    private NotificationLease? HeldNotificationLease(DateTimeOffset now, string? leaseToken = null) =>
        _notificationLease is { } lease && lease.ExpiresAt >= now && (leaseToken is null || string.Equals(lease.Token, leaseToken, StringComparison.Ordinal))
            ? lease
            : null;

    private static DateTimeOffset Later(DateTimeOffset now, TimeSpan duration, string what = "the lease duration") =>
        duration > DateTimeOffset.MaxValue - now
            ? throw new ArgumentOutOfRangeException(
                nameof(duration), duration, $"The store's time {now:O} plus {what} is not a representable time.")
            : now + duration;

    /// <summary>Whether a job in the state holds its unique key: every state but Succeeded, DeadLettered and Cancelled.</summary>
    private static bool HoldsKey(JobState state) =>
        state is JobState.Scheduled or JobState.Enqueued or JobState.Processing or JobState.Awaiting or JobState.Failed
            or JobState.Unroutable;

    /// <summary>The active job holding the key, or null when the key is free.</summary>
    private StoredJob? FindKeyHolder(string key) =>
        _keyTakers.TryGetValue(key, out var taker) && HoldsKey(taker.State) ? taker : null;

    private StoredJob? FindHeld(JobId jobId, string leaseToken) =>
        _jobs.GetValueOrDefault(jobId) is { State: JobState.Processing } job && string.Equals(job.LeaseToken, leaseToken, StringComparison.Ordinal)
            ? job
            : null;

    private StoredJob Insert(NewJob job, JobState state, DateTimeOffset now, DateTimeOffset? scheduledAt, DateTimeOffset? retryAt)
    {
        var id = new JobId((++_lastId).ToString("D19", CultureInfo.InvariantCulture));
        var stored = new StoredJob(id, job, now)
        {
            State = state,
            ScheduledAt = scheduledAt,
            RetryAt = retryAt,
        };
        _jobs.Add(id, stored);
        if (job.UniqueKey is { } key && HoldsKey(state))
        {
            _keyTakers[key] = stored;
        }

        var due = state switch
        {
            JobState.Scheduled => scheduledAt,
            JobState.Failed => retryAt,
            _ => null,
        };
        if (due is { } at)
        {
            _due.Add((at, id));
        }
        else if (state == JobState.Enqueued)
        {
            Enqueue(stored, now);
        }
        else if (state == JobState.Unroutable)
        {
            AddUnroutable(stored);
        }

        return stored;
    }

    /// <summary>Puts the job last among the waiting jobs of its priority: each entry to Enqueued takes a new place.</summary>
    private void Enqueue(StoredJob job, DateTimeOffset now)
    {
        job.EnqueuedAt = now;
        if (!_enqueued.TryGetValue(job.Queue, out var waiting))
        {
            waiting = new SortedSet<WaitingJob>(ByClaimOrder);
            _enqueued.Add(job.Queue, waiting);
        }

        job.EnqueueOrder = ++_lastEnqueueOrder;
        waiting.Add((job.Priority, job.EnqueueOrder, job.Id));
    }

    private void AddUnroutable(StoredJob job)
    {
        if (!_unroutable.TryGetValue(job.Name, out var parked))
        {
            parked = new SortedSet<JobId>(ByValue);
            _unroutable.Add(job.Name, parked);
        }

        parked.Add(job.Id);
    }

    private void RemoveUnroutable(StoredJob job)
    {
        var parked = _unroutable[job.Name];
        parked.Remove(job.Id);
        if (parked.Count == 0)
        {
            _unroutable.Remove(job.Name);
        }
    }

    /// <summary>
    /// Removes the jobs with everything they hold: their history, parameters, log lines and batch membership go with
    /// their records, and their index entries, their places in their states' sets and their unique keys are taken here.
    /// </summary>
    private void Remove(IReadOnlyCollection<StoredJob> removed)
    {
        if (removed.Count == 0)
        {
            return;
        }

        foreach (var job in removed)
        {
            _jobs.Remove(job.Id);
            if (job.UniqueKey is { } key && _keyTakers.GetValueOrDefault(key) == job)
            {
                _keyTakers.Remove(key);
            }

            RemoveFromQueues(job);
        }

        // Scanned once per call, not kept: a map from jobs to entries would have to follow every add and remove. Each
        // entry is cleared from its smaller side: the removed ids looked up in it, or its ids looked up in them.
        var ids = removed.Select(job => job.Id).ToHashSet();
        List<(string Index, string Value)>? emptied = null;
        foreach (var (entry, jobs) in _index)
        {
            var any = false;
            if (ids.Count <= jobs.Count)
            {
                foreach (var id in ids)
                {
                    any |= jobs.Remove(id);
                }
            }
            else
            {
                any = jobs.RemoveWhere(ids.Contains) > 0;
            }

            if (any && jobs.Count == 0)
            {
                (emptied ??= []).Add(entry);
            }
        }

        foreach (var entry in emptied ?? [])
        {
            _index.Remove(entry);
        }
    }

    private static bool IsInRange(DateTimeOffset at, DateTimeOffset? from, DateTimeOffset? before) =>
        (from is null || at >= from) && (before is null || at < before);

    /// <summary>Takes the job out of the set its state keeps it in: due, waiting for a claim, or parked as Unroutable.</summary>
    private void RemoveFromQueues(StoredJob job)
    {
        switch (job.State)
        {
            case JobState.Scheduled or JobState.Failed:
                if ((job.State == JobState.Scheduled ? job.ScheduledAt : job.RetryAt) is { } due)
                {
                    _due.Remove((due, job.Id));
                }

                break;
            case JobState.Enqueued:
                var waiting = _enqueued[job.Queue];
                RemoveEnqueued(job.Queue, waiting, (job.Priority, job.EnqueueOrder, job.Id));
                break;
            case JobState.Unroutable:
                RemoveUnroutable(job);
                break;
        }
    }

    /// <summary>Claims a waiting job for the node: under the caller's lock, once the processing controls admitted it.</summary>
    private ClaimedJob Claim(SortedSet<WaitingJob> waiting, WaitingJob entry, string node, TimeSpan leaseDuration)
    {
        var now = Now();
        var expiresAt = Later(now, leaseDuration);
        var job = _jobs[entry.Id];
        RemoveEnqueued(job.Queue, waiting, entry);
        job.State = JobState.Processing;
        job.Attempt++;
        job.LeaseOwner = node;
        job.LeaseToken = (++_lastLeaseToken).ToString("D19", CultureInfo.InvariantCulture);
        job.LeaseExpiresAt = expiresAt;
        job.ClaimsByToken.Add(job.LeaseToken, job.History.Count);
        job.Record(JobState.Enqueued, JobState.Processing, now, node, JobTransitionReason.Claimed);
        var waited = now > job.EnqueuedAt ? now - job.EnqueuedAt : TimeSpan.Zero;
        return new ClaimedJob(job.ToInfo(), job.LeaseToken, waited);
    }

    private void RemoveEnqueued(string queue, SortedSet<WaitingJob> waiting, WaitingJob entry)
    {
        waiting.Remove(entry);
        if (waiting.Count == 0)
        {
            _enqueued.Remove(queue);
        }
    }

    /// <summary>A frozen copy, so the caller's later changes never reach the store.</summary>
    private static FrozenDictionary<string, string> CopyParameters(IReadOnlyDictionary<string, string> parameters, string paramName)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
        {
            ArgumentNullException.ThrowIfNull(key, paramName);
            ArgumentNullException.ThrowIfNull(value, paramName);
            if ((JobParameters.FindKeyProblem(key) ?? JobParameters.FindValueProblem(value)) is { } problem)
            {
                throw new ArgumentException($"A parameter cannot be stored. {problem}", paramName);
            }

            copy[key] = value;
        }

        return copy.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>Whether the queue is active and below its concurrency limit, counting every node's processing jobs.</summary>
    private bool AdmitsClaim(string queue)
    {
        if (!_queues.TryGetValue(queue, out var settings))
        {
            return true;
        }

        if (settings.IsPaused)
        {
            return false;
        }

        // Counted, not kept: no later change of state can then leave a count behind.
        return settings.ConcurrencyLimit is not { } limit
            || _jobs.Values.Count(job => job.State == JobState.Processing && job.Queue == queue) < limit;
    }

    private void SetQueue(string queue, bool paused, int? limit)
    {
        if (!paused && limit is null)
        {
            _queues.Remove(queue);
        }
        else
        {
            _queues[queue] = new QueueSettings { Name = queue, IsPaused = paused, ConcurrencyLimit = limit };
        }
    }

    private static void RequireQueue(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
        {
            throw new ArgumentException($"The queue is not valid. {problem}", nameof(queue));
        }
    }

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }

    /// <summary>A job as the store holds it; only code under the store's lock touches it.</summary>
    private sealed class StoredJob(JobId id, NewJob job, DateTimeOffset createdAt)
    {
        public JobId Id { get; } = id;

        public string Name { get; } = job.Name;

        public string Queue { get; } = job.Queue;

        public int Priority { get; } = job.Priority;

        public int MaxAttempts { get; } = job.MaxAttempts;

        public string? UniqueKey { get; } = job.UniqueKey;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public JobId? ParentId { get; } = job.ParentId;

        public JobState State { get; set; }

        public DateTimeOffset? ScheduledAt { get; set; }

        public DateTimeOffset? RetryAt { get; set; }

        /// <summary>When the job last entered Enqueued, which is when its wait for a claim began.</summary>
        public DateTimeOffset EnqueuedAt { get; set; }

        /// <summary>The job's place among the waiting jobs of its priority, from its latest entry to Enqueued.</summary>
        public long EnqueueOrder { get; set; }

        public int Attempt { get; set; }

        public string? LeaseOwner { get; set; }

        public string? LeaseToken { get; set; }

        public DateTimeOffset? LeaseExpiresAt { get; set; }

        public bool CancellationRequested { get; set; }

        public IReadOnlyDictionary<string, string> Parameters { get; set; } = JobParameters.None;

        public List<JobTransition> History { get; } = [];

        /// <summary>When the job entered its state: its latest transition, or its creation for a job inserted without one.</summary>
        public DateTimeOffset EnteredStateAt => History.Count > 0 ? History[^1].At : CreatedAt;

        public List<string> LogLines { get; } = [];

        /// <summary>The batch the job is a member of, written by a test; null for none.</summary>
        public string? BatchId { get; set; }

        /// <summary>The index in <see cref="History"/> of the Claimed transition each lease token started.</summary>
        public Dictionary<string, int> ClaimsByToken { get; } = new(StringComparer.Ordinal);

        /// <summary>The occurrence that enqueued the job; null for a job created any other way.</summary>
        public StoredOccurrence? Occurrence { get; set; }

        // Every change of state comes through here, so an occurrence's job records its outcome in the same write.
        public void Record(JobState? from, JobState to, DateTimeOffset at, string node, JobTransitionReason reason, JobFailure? failure = null)
        {
            History.Add(new JobTransition { From = from, To = to, At = at, Node = node, Reason = reason, Failure = failure });
            Occurrence?.JobEntered(to, Id, at);
        }

        public JobSummary ToSummary() => new()
        {
            Id = Id,
            Name = Name,
            State = State,
            Queue = Queue,
            Priority = Priority,
            CreatedAt = CreatedAt,
            ScheduledAt = ScheduledAt,
            RetryAt = RetryAt,
            Attempt = Attempt,
            MaxAttempts = MaxAttempts,
            ParentId = ParentId,
        };

        public JobInfo ToInfo() => new()
        {
            Id = Id,
            Name = Name,
            State = State,
            Queue = Queue,
            Priority = Priority,
            Payload = job.Payload,
            CreatedAt = CreatedAt,
            ScheduledAt = ScheduledAt,
            RetryAt = RetryAt,
            Attempt = Attempt,
            MaxAttempts = MaxAttempts,
            RetryDelays = job.RetryDelays,
            Timeout = job.Timeout,
            UniqueKey = UniqueKey,
            LeaseOwner = LeaseOwner,
            LeaseExpiresAt = LeaseExpiresAt,
            CancellationRequested = CancellationRequested,
            ParentId = ParentId,
            TraceParent = job.TraceParent,
            TraceState = job.TraceState,
            Parameters = Parameters,
        };
    }

    /// <summary>
    /// An occurrence as the store holds it; only code under the store's lock touches it. It records its own outcomes in
    /// <paramref name="lastOutcomes"/>, the store's.
    /// </summary>
    private sealed class StoredOccurrence(
        long id, string recurringJobName, DateTimeOffset scheduledFor, NewJob job, Dictionary<string, RecurringJobOutcome> lastOutcomes)
    {
        // Kept only until the occurrence starts: a waiting occurrence enqueues the job it was created with.
        private NewJob? _job = job;

        public long Id { get; } = id;

        public RecurringOccurrenceState State { get; set; }

        public JobId? JobId { get; set; }

        public RecurringOccurrenceSkipReason? SkipReason { get; private set; }

        public NewJob TakeJob()
        {
            var taken = _job ?? throw new InvalidOperationException($"Occurrence {Id} has already started or been skipped.");
            _job = null;
            return taken;
        }

        public void Skip(RecurringOccurrenceSkipReason reason, DateTimeOffset at)
        {
            State = RecurringOccurrenceState.Skipped;
            SkipReason = reason;
            _job = null;
            lastOutcomes[recurringJobName] = new RecurringJobOutcome
            {
                Kind = RecurringJobOutcomeKind.Skipped, OccurrenceId = Id, ScheduledFor = scheduledFor, SkipReason = reason, At = at,
            };
        }

        /// <summary>Records the outcome when the occurrence's job enters a state that is one.</summary>
        public void JobEntered(JobState state, JobId jobId, DateTimeOffset at)
        {
            RecurringJobOutcomeKind? kind = state switch
            {
                JobState.Succeeded => RecurringJobOutcomeKind.Succeeded,
                JobState.DeadLettered => RecurringJobOutcomeKind.DeadLettered,
                JobState.Cancelled => RecurringJobOutcomeKind.Cancelled,
                _ => null,
            };
            if (kind is { } outcome)
            {
                lastOutcomes[recurringJobName] = new RecurringJobOutcome
                {
                    Kind = outcome, OccurrenceId = Id, ScheduledFor = scheduledFor, JobId = jobId, At = at,
                };
            }
        }

        public RecurringOccurrence ToRecord() => new()
        {
            Id = Id,
            RecurringJobName = recurringJobName,
            State = State,
            ScheduledFor = scheduledFor,
            JobId = JobId,
            SkipReason = SkipReason,
        };
    }
}
