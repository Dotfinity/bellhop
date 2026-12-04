using System.Collections.Frozen;
using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Throttling;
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
/// The instance the constructor creates is bound to the default namespace (<see cref="StoreNamespace.Default"/>). Given
/// to UseStore, it is bound to the node's namespace (<see cref="BellhopOptions.Namespace"/>) over the same contents,
/// so hosts given one instance under different namespaces share one store as <see cref="IJobStore"/> describes.
/// </para>
/// <para>
/// Job ids, batch ids and lease tokens are counters of the whole store, shared by its namespaces, written as 19 digits.
/// Index queries page ids in ordinal order, which is the order the jobs were created in. Of the optional
/// <see cref="StoreCapabilities"/> it reports <see cref="StoreCapabilities.ResultStorage"/> and
/// <see cref="StoreCapabilities.Namespaces"/>.
/// </para>
/// <para>
/// Every call completes synchronously under one lock, that of the whole store, so each is atomic and calls from several
/// threads are safe.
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

    // No valid id sorts before the first or after the second, so with a due time they bound a range of ByDueTime.
    private static readonly JobId LowestId = new("-");
    private static readonly JobId HighestId = new(new string('z', JobId.MaxLength));

    // The earliest NextRunAt first; names break ties.
    private static readonly Comparer<(DateTimeOffset NextRunAt, string Name)> ByNextRunAt =
        Comparer<(DateTimeOffset NextRunAt, string Name)>.Create((x, y) =>
        {
            var byTime = x.NextRunAt.CompareTo(y.NextRunAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Name, y.Name);
        });

    private static readonly Comparer<(string Node, DateTimeOffset TakenAt)> BySampleKey =
        Comparer<(string Node, DateTimeOffset TakenAt)>.Create((x, y) =>
        {
            var byNode = string.CompareOrdinal(x.Node, y.Node);
            return byNode != 0 ? byNode : x.TakenAt.CompareTo(y.TakenAt);
        });

    private const int SchemaVersion = 1;

    /// <summary>Never completes: what a wait for work on this store waits for.</summary>
    private readonly Task _noNotification = new TaskCompletionSource().Task;

    // What every namespace of the store shares. The fields below hold only this namespace's part: there is one instance
    // per namespace (ForNamespace), so they are the namespace's, and another namespace's job id is simply not in them.
    private readonly SharedState _shared;
    private readonly string _namespace;

    private readonly Dictionary<(string Index, string Value), SortedSet<JobId>> _index = [];
    private readonly Dictionary<JobId, StoredJob> _jobs = [];

    // Scheduled jobs by scheduledAt and failed jobs by retryAt: exactly the jobs promotion can move.
    private readonly SortedSet<(DateTimeOffset Due, JobId Id)> _due = new(ByDueTime);

    // Enqueued jobs by queue in claim order: exactly the jobs a claim can take.
    private readonly Dictionary<string, SortedSet<WaitingJob>> _enqueued = new(StringComparer.Ordinal);

    // Unroutable jobs by name, oldest first: exactly the jobs a return can take.
    private readonly Dictionary<string, SortedSet<JobId>> _unroutable = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecurringJobRecord> _recurring = new(StringComparer.Ordinal);

    // Active recurring jobs by NextRunAt: exactly the ones a trigger can find due.
    private readonly SortedSet<(DateTimeOffset NextRunAt, string Name)> _recurringDue = new(ByNextRunAt);

    // The job that last took each unique key. It holds the key while its state is active, which is read at each lookup,
    // so no change of state has to update this.
    private readonly Dictionary<string, StoredJob> _keyTakers = new(StringComparer.Ordinal);

    // The continuations of each parent, kept so that a parent's outcome resolves them without a scan. An entry may hold
    // continuations that no longer await; a resolution drops them, and drops the entry once none awaits.
    private readonly Dictionary<JobId, List<StoredJob>> _continuations = [];

    // Every occurrence by recurring job name, in creation order. Keyed by name, so a removed job's occurrences still
    // count for one created again with its name.
    private readonly Dictionary<string, List<StoredOccurrence>> _occurrences = new(StringComparer.Ordinal);

    // The recurring jobs with a waiting occurrence: exactly the ones a waiting start can move.
    private readonly SortedSet<string> _waitingNames = new(StringComparer.Ordinal);

    // Every stored batch by id, each with its stored members and its batch continuations, so a member's write moves its
    // batch without a scan of the jobs.
    private readonly Dictionary<string, StoredBatch> _batches = new(StringComparer.Ordinal);

    // Every recorded miss of every recurring job name, by id.
    private readonly SortedList<long, RecurringMiss> _misses = [];

    // The namespace's dashboard API keys by name, and their names by key hash: each name and hash is held by one key.
    private readonly Dictionary<string, ApiKeyInfo> _apiKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _apiKeyNames = new(StringComparer.Ordinal);

    // The namespace's node samples, by node ordinally and then by when each was taken: the order they are read in.
    private readonly SortedDictionary<(string Node, DateTimeOffset TakenAt), NodeSample> _samples = new(BySampleKey);

    // The namespace's dashboard launches, oldest first, at most as many as the last record kept.
    private readonly List<LaunchInfo> _launches = [];

    /// <summary>Creates an empty store, bound to the default namespace.</summary>
    /// <param name="timeProvider">The store's clock.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is null.</exception>
    public InMemoryJobStore(TimeProvider timeProvider)
        : this(new SharedState(timeProvider), StoreNamespace.Default)
    {
    }

    private InMemoryJobStore(SharedState shared, string namespaceName)
    {
        _shared = shared;
        _namespace = namespaceName;
        shared.Stores.Add(namespaceName, this);
    }

    /// <summary>
    /// The store bound to <paramref name="namespaceName"/> over this store's contents: this instance for its own
    /// namespace, and for any other the same instance at every call. Does no I/O.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="namespaceName"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="namespaceName"/> is not a valid namespace.</exception>
    internal InMemoryJobStore ForNamespace(string namespaceName)
    {
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        lock (_shared.Gate)
        {
            return _shared.Stores.TryGetValue(namespaceName, out var store) ? store : new InMemoryJobStore(_shared, namespaceName);
        }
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
        return Task.FromResult(StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
    }

    /// <inheritdoc/>
    public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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
    public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        JobTransition.RequireNode(node, nameof(node));
        NewJob.RequireBulkEnqueue(jobs, nameof(jobs));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            // Every holder is found, and an Error refusal thrown, before the first insert, so a refused call stores nothing.
            var holders = new StoredJob?[jobs.Count];
            for (var index = 0; index < jobs.Count; index++)
            {
                var job = jobs[index];
                if (job.UniqueKey is { } key && FindKeyHolder(key) is { } holder)
                {
                    if (job.DuplicatePolicy == DuplicatePolicy.Error)
                    {
                        throw new DuplicateJobException(job.Name, key, holder.Id);
                    }

                    holders[index] = holder;
                }
            }

            var now = Now();
            var creations = new JobCreation[jobs.Count];
            for (var index = 0; index < jobs.Count; index++)
            {
                if (holders[index] is { } holder)
                {
                    creations[index] = new JobCreation(holder.Id, JobCreationOutcome.Duplicate);
                    continue;
                }

                var stored = Insert(jobs[index], JobState.Enqueued, now, scheduledAt: null, retryAt: null);
                stored.Record(null, JobState.Enqueued, now, node, JobTransitionReason.Created);
                creations[index] = new JobCreation(stored.Id, JobCreationOutcome.Created);
            }

            return Task.FromResult<IReadOnlyList<JobCreation>>(creations);
        }
    }

    /// <inheritdoc/>
    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId)?.ToInfo());
        }
    }

    /// <inheritdoc/>
    public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lookAhead, TimeSpan.Zero);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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

            return Task.FromResult(new JobPromotion(promoted, NextDueIn(now, lookAhead)));
        }
    }

    /// <summary>How long after <paramref name="now"/> the earliest later due time comes, if within the look-ahead.</summary>
    private TimeSpan? NextDueIn(DateTimeOffset now, TimeSpan lookAhead)
    {
        if (now == DateTimeOffset.MaxValue)
        {
            return null;
        }

        var until = lookAhead >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + lookAhead;

        // Seeks past the entries due already, which a full batch leaves. The view's first entry is found in log time;
        // its Count would walk the whole view.
        foreach (var (due, _) in _due.GetViewBetween((now.AddTicks(1), LowestId), (until, HighestId)))
        {
            return due - now;
        }

        return null;
    }

    /// <inheritdoc/>
    public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_shared.Maintenance)
            {
                return Task.FromResult<ClaimedJob?>(null);
            }

            var now = Now();
            var throttles = new ThrottleCounts(this, now, claim);
            foreach (var queue in claim.Queues)
            {
                if (!_enqueued.TryGetValue(queue, out var waiting) || !AdmitsClaim(queue))
                {
                    continue;
                }

                WaitingJob? found = null;
                foreach (var candidate in waiting)
                {
                    var job = _jobs[candidate.Id];
                    if (claim.Names.Contains(job.Name) && throttles.Admit(job))
                    {
                        found = candidate;
                        break;
                    }
                }

                if (found is { } entry)
                {
                    return Task.FromResult<ClaimedJob?>(Claim(waiting, entry, claim.Node, claim.LeaseDuration, now));
                }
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

        lock (_shared.Gate)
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
    public Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        Succeed(jobId, leaseToken, node, parameters, result: null, ct);

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId,
        string leaseToken,
        string node,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult result,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Succeed(jobId, leaseToken, node, parameters, result, ct);
    }

    /// <inheritdoc/>
    public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId)?.Result);
        }
    }

    // A success without a result leaves the stored one as it is: only a requeue, which clears it, lets a job succeed again.
    private Task<ResolvedContinuations?> Succeed(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult? result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var stored = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job)
            {
                return Task.FromResult<ResolvedContinuations?>(null);
            }

            var now = Now();
            job.State = JobState.Succeeded;
            job.Parameters = stored ?? job.Parameters;
            job.Result = result ?? job.Result;
            job.LeaseOwner = null;
            job.LeaseToken = null;
            job.LeaseExpiresAt = null;
            job.Record(JobState.Processing, JobState.Succeeded, now, node, JobTransitionReason.Succeeded);
            return Task.FromResult<ResolvedContinuations?>(Finished(job, now, node));
        }
    }

    /// <inheritdoc/>
    public Task<ResolvedContinuations?> MarkJobFailedAsync(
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

        lock (_shared.Gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job ||
                (job.CancellationRequested && (retryDelay is not null || reason == JobTransitionReason.Timeout)))
            {
                return Task.FromResult<ResolvedContinuations?>(null);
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
            return Task.FromResult<ResolvedContinuations?>(
                state == JobState.DeadLettered ? Finished(job, now, node) : ResolvedContinuations.None);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<JobTransition>?>(_jobs.GetValueOrDefault(jobId)?.History.ToArray());
        }
    }

    /// <inheritdoc/>
    public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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
            var resolution = new Resolution();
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
                if (state != JobState.Enqueued)
                {
                    ResolveContinuations(job, now, node, resolution);
                    MoveBatchOf(job, now, node, resolution);
                }
            }

            return Task.FromResult(new LeaseRecovery(recovered, resolution.ToResult()));
        }
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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
    public Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobTransition.RequireNode(node, nameof(node));
        var stored = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (FindHeld(jobId, leaseToken) is not { CancellationRequested: true } job)
            {
                return Task.FromResult<ResolvedContinuations?>(null);
            }

            var now = Now();
            job.State = JobState.Cancelled;
            job.Parameters = stored ?? job.Parameters;
            job.LeaseOwner = null;
            job.LeaseToken = null;
            job.LeaseExpiresAt = null;
            job.Record(JobState.Processing, JobState.Cancelled, now, node, JobTransitionReason.Cancelled, failure);
            return Task.FromResult<ResolvedContinuations?>(Finished(job, now, node));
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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
            job.Result = null;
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

        lock (_shared.Gate)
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
    public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return Task.FromResult<JobDeletion?>(null);
            }

            var found = job.ToInfo();
            if (job.State == JobState.Processing)
            {
                return Task.FromResult<JobDeletion?>(new JobDeletion(found));
            }

            var now = Now();
            var resolution = new Resolution();
            CancelOrphans(job, now, node, resolution);
            Remove([job]);

            // After the removal, which takes the member out of its batch: a deleted member counts as finished and not succeeded.
            MoveBatchOf(job, now, node, resolution);
            return Task.FromResult<JobDeletion?>(new JobDeletion(found, resolution.ToResult()));
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct)
    {
        RequireQueue(queue);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var current = _shared.Queues.GetValueOrDefault(queue);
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

        lock (_shared.Gate)
        {
            var current = _shared.Queues.GetValueOrDefault(queue);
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

        lock (_shared.Gate)
        {
            if (_shared.Maintenance == maintenanceOn)
            {
                return Task.FromResult(false);
            }

            _shared.Maintenance = maintenanceOn;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(new ProcessingControls
            {
                MaintenanceOn = _shared.Maintenance,
                Queues = _shared.Queues.Values.OrderBy(q => q.Name, StringComparer.Ordinal).ToArray(),
            });
        }
    }

    /// <inheritdoc/>
    public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            _shared.Nodes[heartbeat.Node] = new NodeRecord
            {
                Node = heartbeat.Node,
                Names = heartbeat.Names,
                RecurringJobs = heartbeat.RecurringJobs,
                Namespace = _namespace,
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
        {
            var now = Now();
            var routable = _shared.Nodes.Values
                .Where(record => record.BelongsTo(_namespace) && record.IsAliveAt(now, nodeLostAfter))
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

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<NodeRecord>>(
                _shared.Nodes.Values
                    .Where(record => record.Namespace is null || string.Equals(record.Namespace, _namespace, StringComparison.Ordinal))
                    .OrderBy(record => record.Node, StringComparer.Ordinal)
                    .ToList());
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store compares node ids ordinally, by UTF-16 code unit.</remarks>
    public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<NodeRecord>>(
                _shared.Nodes.Values
                    .Where(record => (record.Namespace is null || string.Equals(record.Namespace, _namespace, StringComparison.Ordinal))
                        && (after is null || string.CompareOrdinal(record.Node, after) > 0))
                    .OrderBy(record => record.Node, StringComparer.Ordinal)
                    .Take(maxCount)
                    .ToList());
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store reads every record it holds.</remarks>
    public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_shared.Nodes.Values.Where(record => record.BelongsTo(_namespace)).Max(record => (DateTimeOffset?)record.LastHeartbeatAt));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store compares node ids ordinally, by UTF-16 code unit, and reads every record and sample it holds.</remarks>
    public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(
        DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateNodePage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var records = _shared.Nodes.Values
                .Where(record => record.BelongsTo(_namespace))
                .ToDictionary(record => record.Node, StringComparer.Ordinal);
            var seen = records.Values.Where(record => record.LastHeartbeatAt >= heartbeatSince).Select(record => record.Node);
            if (sampleSince is { } since)
            {
                seen = seen.Concat(_samples.Values.Where(sample => sample.TakenAt >= since).Select(sample => sample.Node));
            }

            return Task.FromResult<IReadOnlyList<SeenNode>>(
                seen
                    .Where(node => after is null || string.CompareOrdinal(node, after) > 0)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .Take(maxCount)
                    .Select(node => new SeenNode { Node = node, Record = records.GetValueOrDefault(node) })
                    .ToList());
        }
    }

    /// <inheritdoc/>
    public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_shared.Maintenance)
            {
                return Task.FromResult(TimeSpan.Zero);
            }

            var now = Now();
            var lag = TimeSpan.Zero;
            foreach (var (queue, waiting) in _enqueued)
            {
                if (_shared.Queues.TryGetValue(queue, out var settings) && settings.IsPaused)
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

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<RecurringJobRecord>>(
                _recurring.Values.OrderBy(job => job.Name, StringComparer.Ordinal).ToList());
        }
    }

    /// <inheritdoc/>
    public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobName(name);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_recurring.GetValueOrDefault(name));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store compares names ordinally, by UTF-16 code unit.</remarks>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateRecurringJobPage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<RecurringJobRecord>>(
                _recurring.Values
                    .Where(job => after is null || string.CompareOrdinal(job.Name, after) > 0)
                    .OrderBy(job => job.Name, StringComparer.Ordinal)
                    .Take(maxCount)
                    .ToList());
        }
    }

    /// <inheritdoc/>
    public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct)
    {
        RecurringJobRecord.Validate(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_recurring.ContainsKey(job.Name))
            {
                return Task.FromResult(false);
            }

            if (IsRecurringNameHeldElsewhere(job.Name))
            {
                throw new InvalidOperationException(
                    $"The recurring job \"{job.Name}\" cannot be added: recurring job names are unique across the store, and " +
                    "another application's namespace holds this one. Give the recurring job another name.");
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<RecurringOccurrence>>(
                _occurrences.TryGetValue(recurringJobName, out var occurrences)
                    ? occurrences.Select(o => o.ToRecord()).ToList()
                    : []);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (!_occurrences.TryGetValue(recurringJobName, out var occurrences))
            {
                return Task.FromResult<IReadOnlyList<RecurringOccurrenceRun>>([]);
            }

            var latest = new List<RecurringOccurrenceRun>(Math.Min(maxCount, occurrences.Count));
            for (var index = occurrences.Count - 1; index >= 0 && latest.Count < maxCount; index--)
            {
                var occurrence = occurrences[index].ToRecord();
                var job = occurrence.JobId is { } jobId ? _jobs.GetValueOrDefault(jobId) : null;
                latest.Add(RecurringOccurrenceRun.Of(occurrence, job?.State, job?.History));
            }

            return Task.FromResult<IReadOnlyList<RecurringOccurrenceRun>>(latest);
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store scans its jobs for each call, and removes the expired ones in ascending id order.</remarks>
    public Task<JobRemoval> RemoveExpiredJobsAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            var expired = _jobs.Values
                .Where(job => HasExpired(job, now, succeededRetention, cancelledRetention, deadLetteredRetention) && !IsHeldByBatch(job))
                .OrderBy(job => job.Id, ByValue)
                .Take(maxCount)
                .ToList();
            var removed = expired.ConvertAll(job => job.ToInfo());
            var resolution = new Resolution();
            foreach (var job in expired)
            {
                CancelOrphans(job, now, node, resolution);
            }

            Remove(expired);
            return Task.FromResult(new JobRemoval(removed, resolution.ToResult()));
        }
    }

    /// <inheritdoc/>
    public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(
                _shared.LastOutcomes.TryGetValue(recurringJobName, out var last) &&
                string.Equals(last.Namespace, _namespace, StringComparison.Ordinal)
                    ? last.Outcome
                    : null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct)
    {
        var names = StorePages.ValidateRecurringJobNames(recurringJobNames, nameof(recurringJobNames));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var outcomes = new Dictionary<string, RecurringJobOutcome>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (_shared.LastOutcomes.TryGetValue(name, out var last) && string.Equals(last.Namespace, _namespace, StringComparison.Ordinal))
                {
                    outcomes.Add(name, last.Outcome);
                }
            }

            return Task.FromResult<IReadOnlyDictionary<string, RecurringJobOutcome>>(outcomes);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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

        lock (_shared.Gate)
        {
            var now = Now();
            var read = write.Read;
            if (!_recurring.TryGetValue(read.Name, out var stored) || stored.Version != read.Version ||
                now >= write.LandsBefore || (write.IsTrigger && (_shared.Maintenance || read.NextRunAt > now)))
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
                    Id = ++_shared.LastMissId,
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
                var recorded = miss;
                _shared.Events.Add(NotificationTrigger.RecurringLate, _shared.Events.Misses, position =>
                    new AlertEvent(position, _namespace, string.Create(CultureInfo.InvariantCulture, $"miss:{recorded.Id}"), read.Name)
                    {
                        MissId = recorded.Id,
                    });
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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
    public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobTransition.RequireNode(node, nameof(node));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { State: JobState.Enqueued } job)
            {
                return Task.FromResult(new JobClaimById(JobClaimByIdOutcome.NotEnqueued));
            }

            if (_shared.Maintenance || !AdmitsClaim(job.Queue))
            {
                return Task.FromResult(new JobClaimById(JobClaimByIdOutcome.ProcessingControls));
            }

            var now = Now();
            var throttles = new ThrottleCounts(this, now, claim: null);
            if (!throttles.AdmitsKey(job))
            {
                return Task.FromResult(new JobClaimById(JobClaimByIdOutcome.ConcurrencyKeyHeld));
            }

            if (!throttles.AdmitsRate(job))
            {
                return Task.FromResult(new JobClaimById(JobClaimByIdOutcome.RateLimitReached));
            }

            return Task.FromResult(new JobClaimById(
                Claim(_enqueued[job.Queue], (job.Priority, job.EnqueueOrder, job.Id), node, leaseDuration, now)));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, long>>(_enqueued
                .Where(queue => queue.Value.Count > 0)
                .ToDictionary(queue => queue.Key, queue => (long)queue.Value.Count, StringComparer.Ordinal));
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store compares names ordinally, by UTF-16 code unit.</remarks>
    public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateQueuePage(after, maxCount);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<QueueSummary>>(_enqueued
                .Where(queue => queue.Value.Count > 0)
                .Select(queue => queue.Key)
                .Union(_shared.Queues.Keys, StringComparer.Ordinal)
                .Where(name => after is null || string.CompareOrdinal(name, after) > 0)
                .Order(StringComparer.Ordinal)
                .Take(maxCount)
                .Select(name =>
                {
                    var settings = _shared.Queues.GetValueOrDefault(name);
                    return new QueueSummary
                    {
                        Name = name,
                        Depth = _enqueued.TryGetValue(name, out var waiting) ? waiting.Count : 0,
                        IsPaused = settings?.IsPaused ?? false,
                        ConcurrencyLimit = settings?.ConcurrencyLimit,
                    };
                })
                .ToList());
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now) is not null)
            {
                return Task.FromResult<NotificationLease?>(null);
            }

            var token = (++_shared.LastLeaseToken).ToString("D19", CultureInfo.InvariantCulture);
            _shared.NotificationLease = new NotificationLease(token, node, Later(now, leaseDuration));
            return Task.FromResult<NotificationLease?>(_shared.NotificationLease);
        }
    }

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            var renewed = Later(now, leaseDuration);
            _shared.NotificationLease = held with { ExpiresAt = renewed > held.ExpiresAt ? renewed : held.ExpiresAt };
            return Task.FromResult<DateTimeOffset?>(_shared.NotificationLease.ExpiresAt);
        }
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (!string.Equals(_shared.NotificationLease?.Token, leaseToken, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _shared.NotificationLease = null;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult(false);
            }

            _shared.NotificationRules = new NotificationRuleSet(held.Node, now, [.. rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal)]);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_shared.NotificationRules);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct)
    {
        NewNotificationDelivery.Validate(delivery, nameof(delivery));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult<NotificationDelivery?>(null);
            }

            var created = new NotificationDelivery
            {
                Id = ++_shared.LastDeliveryId,
                Rule = delivery.Rule,
                Subject = delivery.Subject,
                State = delivery.State,
                IsTest = delivery.IsTest,
                IsDigest = delivery.IsDigest,
                CreatedAt = now,
                UpdatedAt = now,
                Node = held.Node,
                NextAttemptAt = now,
            };
            _shared.Deliveries.Add(created.Id, created);
            return Task.FromResult<NotificationDelivery?>(created);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct)
    {
        NotificationDeliveryUpdate.Validate(update, nameof(update));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held
                || _shared.Deliveries.GetValueOrDefault(update.Id) is not { State: NotificationDeliveryState.Pending } pending)
            {
                return Task.FromResult<NotificationDelivery?>(null);
            }

            var written = pending with
            {
                State = update.State,
                Attempts = update.Attempts,
                UpdatedAt = now,
                Node = held.Node,
                NextAttemptAt = update.State == NotificationDeliveryState.Pending ? Later(now, update.RetryAfter, "the retry delay") : pending.NextAttemptAt,
                LastError = update.LastError ?? pending.LastError,
            };
            _shared.Deliveries[written.Id] = written;
            return Task.FromResult<NotificationDelivery?>(written);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<NotificationDelivery>>(
                [.. _shared.Deliveries.Values.Where(d => d.Id > after).Take(maxCount)]);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            return Task.FromResult<IReadOnlyList<NotificationDelivery>>(
                [.. _shared.Deliveries.Values
                    .Where(d => d.State == NotificationDeliveryState.Pending && d.NextAttemptAt <= now)
                    .OrderBy(d => d.NextAttemptAt)
                    .ThenBy(d => d.Id)
                    .Take(maxCount)]);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_shared.NotificationRules is not { } published || !published.Rules.Any(r => string.Equals(r.Rule.Name, rule, StringComparison.Ordinal)))
            {
                return Task.FromResult<NotificationDelivery?>(null);
            }

            if (_shared.Deliveries.Values.FirstOrDefault(d => d is { State: NotificationDeliveryState.Pending, IsTest: true } && string.Equals(d.Rule, rule, StringComparison.Ordinal))
                is { } pending)
            {
                return Task.FromResult<NotificationDelivery?>(pending);
            }

            var now = Now();
            var created = new NotificationDelivery
            {
                Id = ++_shared.LastDeliveryId,
                Rule = rule,
                Subject = NotificationDelivery.TestSubject,
                State = NotificationDeliveryState.Pending,
                IsTest = true,
                CreatedAt = now,
                UpdatedAt = now,
                Node = node,
                NextAttemptAt = now,
            };
            _shared.Deliveries.Add(created.Id, created);
            return Task.FromResult<NotificationDelivery?>(created);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<NotificationDelivery>>(
                [.. _shared.Deliveries.Values.Reverse().Where(d => state is null || d.State == state).Take(maxCount)]);
        }
    }

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct)
    {
        NotificationFiring.Validate(firing, nameof(firing));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            return Task.FromResult(
                HeldNotificationLease(now, leaseToken) is { } held ? CreateRuleDelivery(firing, now, held.Node) : null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult<IReadOnlyList<NotificationDelivery>?>(null);
            }

            var digests = new List<NotificationDelivery>();
            foreach (var ended in _shared.RuleCooldowns.Values.Where(c => !IsOpen(c, now)).ToList())
            {
                _shared.RuleCooldowns.Remove(ended.Id);
                if (_shared.LatestRuleCooldowns.GetValueOrDefault(ended.Rule) == ended)
                {
                    _shared.LatestRuleCooldowns.Remove(ended.Rule);
                }

                if (ended.CappedDeliveries == 0)
                {
                    continue;
                }

                var digest = new NotificationDelivery
                {
                    Id = ++_shared.LastDeliveryId,
                    Rule = ended.Rule,
                    Subject = NotificationDelivery.DigestSubject,
                    State = NotificationDeliveryState.Pending,
                    IsDigest = true,
                    Digest = new NotificationDigest
                    {
                        SuppressedDeliveries = ended.CappedDeliveries,
                        SuppressedSubjects = ended.CappedSubjects.Count,
                        Subjects = [.. ended.CappedSubjects.Take(NotificationDigest.MaxSubjects)],
                    },
                    CreatedAt = now,
                    UpdatedAt = now,
                    Node = held.Node,
                    NextAttemptAt = now,
                };
                _shared.Deliveries.Add(digest.Id, digest);
                digests.Add(digest);
            }

            // A closed subject cooldown decides as no entry does, so dropping it keeps the map to the open ones.
            foreach (var closed in _shared.SubjectCooldowns.Where(entry => !IsOpen(entry.Value, now)).Select(entry => entry.Key).ToList())
            {
                _shared.SubjectCooldowns.Remove(closed);
            }

            return Task.FromResult<IReadOnlyList<NotificationDelivery>?>(digests);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// This store logs the events from the moment a version of a rule that watches them is recorded, and drops them
    /// once every such version has read past them. Versions are never removed, so one that is edited away and never
    /// evaluated again keeps every later event of its trigger logged for the life of the process, and the delivered
    /// marks only grow. A condition is read from every namespace's jobs, nodes and recurring
    /// jobs at each evaluation; a failure rate is counted exactly over the window from the jobs' histories, so a removed
    /// job's attempts no longer count.
    /// </remarks>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct)
    {
        NotificationEvaluation.Validate(evaluation, nameof(evaluation));
        ArgumentNullException.ThrowIfNull(leaseToken);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            if (HeldNotificationLease(now, leaseToken) is not { } held)
            {
                return Task.FromResult<NotificationEvaluationResult?>(null);
            }

            var rule = evaluation.Rule;
            var lostAt = evaluation.NodeLostAfter < now - DateTimeOffset.MinValue ? now - evaluation.NodeLostAfter : DateTimeOffset.MinValue;
            var deliveries = new List<NotificationDelivery>();
            var more = false;
            if (NotificationEvaluation.WatchesEvents(rule.Trigger))
            {
                var events = _shared.Events;
                var key = new RuleVersionKey(rule.Name, rule.Trigger, rule.Threshold, rule.Tolerance);
                if (!events.Versions.TryGetValue(key, out var version))
                {
                    events.Versions.Add(key, new RuleVersion(events.LastPosition, lostAt));
                    events.Watch(rule.Trigger);
                    return Task.FromResult<NotificationEvaluationResult?>(
                        new NotificationEvaluationResult { Started = true, Deliveries = [], More = false });
                }

                var firing = new Firing(evaluation, held.Node, now, deliveries);
                more = rule.Trigger switch
                {
                    NotificationTrigger.DeadLettered => FireLogged(firing, version, events.DeadLetters, isStart: false, static _ => true, static _ => true),
                    NotificationTrigger.RepeatedFailures => FireLogged(
                        firing, version, events.FailedAttempts, isStart: false, e => e.Attempt == rule.Threshold, static _ => true),
                    NotificationTrigger.RecurringLate => FireLogged(firing, version, events.Misses, isStart: false, static _ => true, static _ => true)
                        | FireLogged(firing, version, events.OccurrenceStarts, isStart: true, static _ => true, e => e.Lateness > rule.Tolerance),
                    _ => FireLostNodes(firing, version, lostAt),
                };
            }

            // RecurringLate's condition runs even after a full page of its events: its skips make a repeat harmless, and
            // waiting for the events to run dry would never run it under a steady load of occurrences.
            if (NotificationEvaluation.WatchesConditions(rule.Trigger))
            {
                more |= FireConditions(new Firing(evaluation, held.Node, now, deliveries));
            }

            return Task.FromResult<NotificationEvaluationResult?>(
                new NotificationEvaluationResult { Started = false, Deliveries = deliveries, More = more });
        }
    }

    /// <inheritdoc/>
    public Task RecordNodeStoppedAsync(string node, CancellationToken ct)
    {
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_shared.Nodes.TryGetValue(node, out var record))
            {
                _shared.Nodes[node] = new NodeRecord
                {
                    Node = record.Node,
                    Names = record.Names,
                    RecurringJobs = record.RecurringJobs,
                    Namespace = record.Namespace,
                    LastHeartbeatAt = record.LastHeartbeatAt,
                    StoppedAt = Now(),
                };
            }

            return Task.CompletedTask;
        }
    }

    /// <inheritdoc/>
    public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct)
    {
        NewApiKey.Validate(key, nameof(key));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_apiKeys.ContainsKey(key.Name) || _apiKeyNames.ContainsKey(key.KeyHash))
            {
                return Task.FromResult(false);
            }

            _apiKeys.Add(key.Name, new ApiKeyInfo
            {
                Name = key.Name,
                Scope = key.Scope,
                KeyHash = key.KeyHash,
                CreatedBy = key.CreatedBy,
                Dashboard = key.Dashboard,
                CreatedAt = key.CreatedAt.ToUniversalTime(),
                ExpiresAt = key.ExpiresAt?.ToUniversalTime(),
                State = ApiKeyState.Active,
            });
            _apiKeyNames.Add(key.KeyHash, key.Name);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        NewApiKey.RequireKeyHash(keyHash, nameof(keyHash));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_apiKeyNames.TryGetValue(keyHash, out var name) ? _apiKeys[name] : null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<ApiKeyInfo>>([.. _apiKeys.Values.OrderBy(k => k.Name, StringComparer.Ordinal)]);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateApiKeyPage(dashboard, after, maxCount);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<ApiKeyInfo>>(
            [
                .. _apiKeys.Values
                    .Where(k => string.Equals(k.Dashboard, dashboard, StringComparison.Ordinal))
                    .Where(k => after is null || string.CompareOrdinal(k.Name, after) > 0)
                    .OrderBy(k => k.Name, StringComparer.Ordinal)
                    .Take(maxCount),
            ]);
        }
    }

    /// <inheritdoc/>
    public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_apiKeys.GetValueOrDefault(name));
        }
    }

    /// <inheritdoc/>
    public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (!_apiKeys.TryGetValue(name, out var key))
            {
                return Task.FromResult(ApiKeyRevocationOutcome.NotFound);
            }

            if (key.State != ApiKeyState.Active)
            {
                return Task.FromResult(ApiKeyRevocationOutcome.NotActive);
            }

            _apiKeys[name] = WithState(key, ApiKeyState.Revoked);
            return Task.FromResult(ApiKeyRevocationOutcome.Revoked);
        }
    }

    /// <inheritdoc/>
    public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var expired = _apiKeys.Values.Where(k => k.State == ApiKeyState.Active && k.ExpiresAt <= now).ToList();
            foreach (var key in expired)
            {
                _apiKeys[key.Name] = WithState(key, ApiKeyState.Expired);
            }

            return Task.FromResult(expired.Count);
        }
    }

    /// <inheritdoc/>
    public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct)
    {
        NodeSample.Validate(sample, nameof(sample));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var takenAt = sample.TakenAt.ToUniversalTime();
            _samples.TryAdd((sample.Node, takenAt), new NodeSample
            {
                Node = sample.Node,
                TakenAt = takenAt,
                Cpu = sample.Cpu,
                WorkingSet = sample.WorkingSet,
                GcHeap = sample.GcHeap,
                ThreadPoolQueue = sample.ThreadPoolQueue,
                InFlight = sample.InFlight,
                Concurrency = sample.Concurrency,
                WorkerUtilisation = sample.WorkerUtilisation,
            });
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<NodeSample>>([.. _samples.Values.Where(sample => sample.TakenAt >= since)]);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        var named = StorePages.ValidateNodes(nodes, nameof(nodes)).ToHashSet(StringComparer.Ordinal);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<NodeSample>>([.. _samples.Values.Where(sample => named.Contains(sample.Node) && sample.TakenAt >= since)]);
        }
    }

    /// <inheritdoc/>
    public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var expired = _samples.Where(entry => entry.Key.TakenAt < before).Take(maxCount).Select(entry => entry.Key).ToList();
            foreach (var key in expired)
            {
                _samples.Remove(key);
            }

            return Task.FromResult(expired.Count);
        }
    }

    /// <inheritdoc/>
    public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct)
    {
        NewLaunch.Validate(launch, nameof(launch));
        if (launch.JobId is { } jobId && !IsIdOfThisStore(jobId))
        {
            throw NewLaunch.ForeignJobId(nameof(launch));
        }

        NewLaunch.RequireKeep(keep, nameof(keep));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var id = ++_shared.LastLaunchId;
            _launches.Add(new LaunchInfo
            {
                Id = id,
                Kind = launch.Kind,
                JobName = launch.JobName,
                JobId = launch.JobId,
                RecurringJobName = launch.RecurringJobName,
                LaunchedBy = launch.LaunchedBy,
                LaunchedAt = launch.LaunchedAt.ToUniversalTime(),
            });
            if (_launches.Count > keep)
            {
                _launches.RemoveRange(0, _launches.Count - keep);
            }

            return Task.FromResult(id);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult<IReadOnlyList<LaunchInfo>>([.. Enumerable.Reverse(_launches).Take(maxCount)]);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Tags are in ordinal order, and a page's cursor is its last tag.</remarks>
    public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            // One more than the page holds, to tell whether another page follows.
            var tags = _index
                .Where(entry => string.Equals(entry.Key.Index, IJobIndex.TagIndex, StringComparison.Ordinal)
                    && (page.After is null || string.CompareOrdinal(entry.Key.Value, page.After) > 0))
                .OrderBy(entry => entry.Key.Value, StringComparer.Ordinal)
                .Take(page.Size + 1)
                .ToList();
            var summaries = tags.Take(page.Size).Select(entry => new TagSummary
            {
                Tag = entry.Key.Value,
                Jobs = entry.Value.Count,
                Succeeded = entry.Value.Count(id => _jobs.GetValueOrDefault(id) is { State: JobState.Succeeded }),
                DeadLettered = entry.Value.Count(id => _jobs.GetValueOrDefault(id) is { State: JobState.DeadLettered }),
            }).ToArray();
            return Task.FromResult(new TagSummaryList
            {
                Tags = summaries,
                Next = tags.Count > page.Size ? summaries[^1].Tag : null,
            });
        }
    }

    /// <inheritdoc/>
    /// <remarks>Waiting jobs are counted among every enqueued job of the namespace.</remarks>
    public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct)
    {
        ThrottleKeyState.ValidateRead(after, maxCount);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            // Every namespace's holders: a key's Max holds across the store, as throttles are shared by name.
            var running = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var job in _shared.Stores.Values.SelectMany(view => view._jobs.Values))
            {
                if (job is { State: JobState.Processing, ConcurrencyKey: { } held })
                {
                    running[held] = running.GetValueOrDefault(held) + 1;
                }
            }

            var keys = _shared.ConcurrencyKeyMax.Keys
                .Union(_shared.RateLimits.Keys, StringComparer.Ordinal)
                .Union(running.Keys, StringComparer.Ordinal)
                .Where(key => after is null || string.CompareOrdinal(key, after) > 0)
                .Order(StringComparer.Ordinal)
                .Take(maxCount)
                .ToList();
            if (keys.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<ThrottleKeyState>>([]);
            }

            var listed = keys.ToHashSet(StringComparer.Ordinal);
            var holders = new Dictionary<string, SortedSet<JobId>>(StringComparer.Ordinal);
            foreach (var job in _jobs.Values)
            {
                if (job is { State: JobState.Processing, ConcurrencyKey: { } held } && listed.Contains(held))
                {
                    if (!holders.TryGetValue(held, out var ids))
                    {
                        ids = new SortedSet<JobId>(ByValue);
                        holders.Add(held, ids);
                    }

                    ids.Add(job.Id);
                }
            }

            var waiting = new Dictionary<string, (long Count, DateTimeOffset Since)>(StringComparer.Ordinal);
            foreach (var entry in _enqueued.Values.SelectMany(queue => queue))
            {
                var job = _jobs[entry.Id];
                if (job.ConcurrencyKey is { } key && listed.Contains(key))
                {
                    waiting[key] = waiting.TryGetValue(key, out var seen)
                        ? (seen.Count + 1, job.EnqueuedAt < seen.Since ? job.EnqueuedAt : seen.Since)
                        : (1, job.EnqueuedAt);
                }
            }

            var states = keys.Select(key =>
            {
                var hasWaiting = waiting.TryGetValue(key, out var waits);
                return new ThrottleKeyState
                {
                    Key = key,
                    ConcurrencyKeyMax = _shared.ConcurrencyKeyMax.TryGetValue(key, out var max) ? max : null,
                    RateLimit = _shared.RateLimits.GetValueOrDefault(key),
                    Running = running.GetValueOrDefault(key),
                    Holders = holders.TryGetValue(key, out var ids) ? [.. ids.Take(ThrottleKeyState.MaxListedHolders)] : [],
                    Waiting = hasWaiting ? waits.Count : 0,
                    WaitingSince = hasWaiting ? waits.Since : null,
                };
            }).ToArray();
            return Task.FromResult<IReadOnlyList<ThrottleKeyState>>(states);
        }
    }

    /// <inheritdoc/>
    public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ContinuationRules.RequireJobCondition(condition, nameof(condition));
        if (job.ParentId is not { } parentId)
        {
            throw new ArgumentException("A continuation needs the parent id of the job it continues.", nameof(job));
        }

        ContinuationRules.RequireNoTime(job, nameof(job));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (!_jobs.TryGetValue(parentId, out var parent))
            {
                return Task.FromResult<JobCreation?>(null);
            }

            if (job.UniqueKey is { } key && FindKeyHolder(key) is { } holder)
            {
                return Task.FromResult<JobCreation?>(new JobCreation(holder.Id, JobCreationOutcome.Duplicate));
            }

            var now = Now();
            var (state, reason) = ContinuationRules.Resolve(parent.State, condition) ?? (JobState.Awaiting, JobTransitionReason.Created);
            var stored = Insert(job, state, now, scheduledAt: null, retryAt: null, condition);
            stored.Record(null, state, now, node, reason);
            if (state == JobState.Awaiting)
            {
                AddContinuation(parentId, stored);
            }

            return Task.FromResult<JobCreation?>(new JobCreation(stored.Id, JobCreationOutcome.Created, state));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(steps);
        JobTransition.RequireNode(node, nameof(node));
        if (steps.Count == 0)
        {
            throw new ArgumentException("A chain has at least one step.", nameof(steps));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i] ?? throw new ArgumentNullException(nameof(steps), $"Step {i} of the chain is null.");
            ContinuationRules.RequireNoTime(step, nameof(steps));
            if (i > 0 && step.ParentId is not null)
            {
                throw new ArgumentException(
                    $"Step {i} of the chain has a parent id; every step after the first continues the step before it.", nameof(steps));
            }
        }

        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            // Every step is decided before anything is written, so a refused step leaves the store as it was. The ids the
            // stored steps will take are known, as nothing else takes one under the lock.
            var creations = new List<JobCreation>(steps.Count);
            var planned = new List<(NewJob Step, JobId Id, JobId? Continues)>(steps.Count);
            var keysInChain = new Dictionary<string, JobId>(StringComparer.Ordinal);
            JobId? previous = null;
            foreach (var step in steps)
            {
                var holder = step.UniqueKey is not { } key ? null
                    : keysInChain.TryGetValue(key, out var earlier) ? earlier
                    : FindKeyHolder(key)?.Id;
                if (holder is not null)
                {
                    creations.Add(new JobCreation(holder, JobCreationOutcome.Duplicate));
                    if (step.DuplicatePolicy == DuplicatePolicy.Error)
                    {
                        return Task.FromResult<IReadOnlyList<JobCreation>>(creations);
                    }

                    // The holder is active, so the next step awaits it as it would await a step of its own.
                    previous = holder;
                    continue;
                }

                var id = IdOf(_shared.LastId + planned.Count + 1);
                planned.Add((step, id, previous));
                creations.Add(new JobCreation(id, JobCreationOutcome.Created, previous is null ? JobState.Enqueued : JobState.Awaiting));
                if (step.UniqueKey is { } taken)
                {
                    keysInChain[taken] = id;
                }

                previous = id;
            }

            var now = Now();
            foreach (var (step, id, continues) in planned)
            {
                var state = continues is null ? JobState.Enqueued : JobState.Awaiting;
                var stored = continues is null
                    ? Insert(step, state, now, scheduledAt: null, retryAt: null)
                    : Insert(step, state, now, scheduledAt: null, retryAt: null, ContinuationCondition.OnSuccess, continues);
                if (stored.Id != id)
                {
                    throw new InvalidOperationException(
                        $"The in-memory store gave a chain step the id {stored.Id}, not the {id} it decided the chain with.");
                }

                stored.Record(null, state, now, node, JobTransitionReason.Created);
                if (continues is not null)
                {
                    AddContinuation(continues, stored);
                }
            }

            return Task.FromResult<IReadOnlyList<JobCreation>>(creations);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Always throws <see cref="NotSupportedException"/> once the arguments are checked: process memory takes part in no database transaction.</remarks>
    public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(transaction);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException(
            $"The store {GetType().FullName} does not support transactional enqueue " +
            $"({nameof(StoreCapabilities)}.{nameof(StoreCapabilities.TransactionalEnqueue)}), so a job cannot be created " +
            "inside a database transaction on it, and nothing was stored.");
    }

    /// <inheritdoc/>
    public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        JobTransition.RequireNode(node, nameof(node));
        if (batch.Members.Count == 0)
        {
            throw new ArgumentException("A batch has at least one member.", nameof(batch));
        }

        foreach (var member in batch.Members)
        {
            ContinuationRules.RequireNoTime(member, nameof(batch));
        }

        foreach (var continuation in batch.Continuations)
        {
            ContinuationRules.RequireBatchCondition(continuation.Condition, nameof(batch));
            ContinuationRules.RequireNoTime(continuation.Job, nameof(batch));
            if (continuation.Job.ParentId is not null)
            {
                throw new ArgumentException("A batch continuation continues its batch, not a job, so it has no parent id.", nameof(batch));
            }
        }

        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            // Every job is decided before anything is written, so a refused one leaves the store as it was. The ids the
            // stored jobs will take are known, as nothing else takes one under the lock.
            var planned = new List<(NewJob Job, JobId Id, ContinuationCondition? Condition)>();
            var keysInBatch = new Dictionary<string, JobId>(StringComparer.Ordinal);
            var members = new List<JobCreation>(batch.Members.Count);
            var continuations = new List<JobCreation>(batch.Continuations.Count);

            // Null when the job is planned; otherwise whether its key's holder ends the call under the Error policy.
            bool? Duplicate(NewJob job, List<JobCreation> creations)
            {
                var holder = job.UniqueKey is not { } key ? null
                    : keysInBatch.TryGetValue(key, out var earlier) ? earlier
                    : FindKeyHolder(key)?.Id;
                if (holder is null)
                {
                    return null;
                }

                creations.Add(new JobCreation(holder, JobCreationOutcome.Duplicate));
                return job.DuplicatePolicy == DuplicatePolicy.Error;
            }

            JobId Plan(NewJob job, ContinuationCondition? condition)
            {
                var id = IdOf(_shared.LastId + planned.Count + 1);
                planned.Add((job, id, condition));
                if (job.UniqueKey is { } taken)
                {
                    keysInBatch[taken] = id;
                }

                return id;
            }

            foreach (var member in batch.Members)
            {
                switch (Duplicate(member, members))
                {
                    case true:
                        return Task.FromResult(new BatchCreation(null, null, members, continuations));
                    case null:
                        members.Add(new JobCreation(Plan(member, condition: null), JobCreationOutcome.Created, JobState.Enqueued));
                        break;
                }
            }

            var memberCount = planned.Count;
            var state = BatchRules.StateAtCreation(memberCount);
            foreach (var continuation in batch.Continuations)
            {
                switch (Duplicate(continuation.Job, continuations))
                {
                    case true:
                        return Task.FromResult(new BatchCreation(null, null, members, continuations));
                    case null:
                        var released = BatchRules.Release(state, continuation.Condition) is not null;
                        continuations.Add(new JobCreation(
                            Plan(continuation.Job, continuation.Condition), JobCreationOutcome.Created,
                            released ? JobState.Enqueued : JobState.Awaiting));
                        break;
                }
            }

            var now = Now();
            var stored = new StoredBatch(Digits(++_shared.LastBatchId), batch.Name, memberCount, now) { State = state };
            _batches.Add(stored.Id, stored);
            foreach (var (job, id, condition) in planned)
            {
                var (jobState, reason) = condition is not { } given ? (JobState.Enqueued, JobTransitionReason.Created)
                    : BatchRules.Release(state, given) is { } release ? (JobState.Enqueued, release)
                    : (JobState.Awaiting, JobTransitionReason.Created);
                var created = Insert(job, jobState, now, scheduledAt: null, retryAt: null, condition, batchId: stored.Id);
                if (created.Id != id)
                {
                    throw new InvalidOperationException(
                        $"The in-memory store gave a batch job the id {created.Id}, not the {id} it decided the batch with.");
                }

                created.Record(null, jobState, now, node, reason);
                if (condition is null)
                {
                    stored.Members.Add(created);
                }
                else if (jobState == JobState.Awaiting)
                {
                    stored.Continuations.Add(created);
                }
            }

            return Task.FromResult(new BatchCreation(stored.Id, state, members, continuations));
        }
    }

    /// <inheritdoc/>
    public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batchId);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_batches.GetValueOrDefault(batchId)?.ToInfo());
        }
    }

    /// <inheritdoc/>
    /// <remarks>This store scans its batches for each call.</remarks>
    public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
        TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cancelledRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadLetteredRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var now = Now();
            var finished = _batches.Values
                .Where(batch => batch.State != BatchState.Open)
                .OrderBy(batch => batch.Id, StringComparer.Ordinal)
                .ToList();
            var removals = new List<BatchRemoval>();
            var membersRemoved = 0;
            foreach (var batch in finished)
            {
                if (removals.Count == maxCount)
                {
                    break;
                }

                if (!batch.Members.TrueForAll(member => HasExpired(member, now, succeededRetention, cancelledRetention, deadLetteredRetention)))
                {
                    continue;
                }

                if (removals.Count > 0 && membersRemoved + batch.Members.Count > maxCount)
                {
                    break;
                }

                var removal = RemoveBatch(batch, now, node);
                removals.Add(removal);
                membersRemoved += removal.Members.Count;
            }

            return Task.FromResult<IReadOnlyList<BatchRemoval>>(removals);
        }
    }

    /// <summary>Every stored job, in the order the jobs were created, for the test harness's assertions.</summary>
    internal IReadOnlyList<JobInfo> ListJobs()
    {
        lock (_shared.Gate)
        {
            return _jobs.Values.OrderBy(job => job.Id.Value, StringComparer.Ordinal).Select(job => job.ToInfo()).ToList();
        }
    }

    /// <summary>How many jobs are enqueued, for the test harness's run limit.</summary>
    internal int CountEnqueuedJobs()
    {
        lock (_shared.Gate)
        {
            return _enqueued.Values.Sum(waiting => waiting.Count);
        }
    }

    /// <summary>The queues that hold an enqueued job, in ordinal order, which is the order the test harness drains them in.</summary>
    internal IReadOnlyList<string> ListQueuesWithEnqueuedJobs()
    {
        lock (_shared.Gate)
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
        lock (_shared.Gate)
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
        lock (_shared.Gate)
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
    /// an active state holds its unique key, as a created one does. With a <paramref name="condition"/>, the job is a
    /// continuation of the job its <see cref="NewJob.ParentId"/> names, in whatever state is given, and that job's outcome
    /// resolves it while it awaits; the parent need not be stored. With a <paramref name="batchId"/>, the job belongs to that
    /// stored batch: with no condition it is a member, counted in the batch's member count; with a batch condition, and no
    /// parent id, it is a batch continuation, which the batch's moves resolve while it awaits. The batch is not moved. No
    /// transition is recorded.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A job condition is given for a job with no parent id, a batch condition without a batch id or for a job with a parent
    /// id, or a batch id with a job condition.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The job would be active with a unique key that an active job already holds, a state no store may reach; or no
    /// stored batch has <paramref name="batchId"/>.
    /// </exception>
    internal JobId InsertForTest(
        NewJob job,
        JobState state,
        DateTimeOffset? scheduledAt = null,
        DateTimeOffset? retryAt = null,
        int attempt = 0,
        string? leaseToken = null,
        IReadOnlyDictionary<string, string>? parameters = null,
        ContinuationCondition? condition = null,
        string? batchId = null)
    {
        var copied = parameters is null ? null : CopyParameters(parameters, nameof(parameters));
        var batchCondition = condition is { } given && ContinuationRules.IsBatchCondition(given);
        if (batchCondition ? batchId is null || job.ParentId is not null : condition is not null && (job.ParentId is null || batchId is not null))
        {
            throw new ArgumentException(
                "A continuation needs the parent id of the job it continues and no batch id, and a batch continuation a batch id and no parent id.",
                nameof(condition));
        }

        lock (_shared.Gate)
        {
            if (HoldsKey(state) && job.UniqueKey is { } key && FindKeyHolder(key) is { } holder)
            {
                throw new InvalidOperationException(
                    $"The active job {holder.Id} already holds the job's unique key, so a second active job cannot hold it.");
            }

            StoredBatch? batch = null;
            if (batchId is not null && !_batches.TryGetValue(batchId, out batch))
            {
                throw new InvalidOperationException($"The store has no batch {batchId} to put the job in.");
            }

            var stored = Insert(job, state, Now(), scheduledAt?.ToUniversalTime(), retryAt?.ToUniversalTime(), condition, batchId: batchId);
            stored.Attempt = attempt;
            stored.LeaseToken = leaseToken;
            stored.Parameters = copied ?? stored.Parameters;
            if (condition is not null && job.ParentId is { } parentId)
            {
                AddContinuation(parentId, stored);
            }
            else if (batch is not null && condition is null)
            {
                batch.Members.Add(stored);
                batch.MemberCount++;
            }
            else if (batch is not null)
            {
                batch.Continuations.Add(stored);
            }

            return stored.Id;
        }
    }

    /// <summary>
    /// Removes a job directly, in any state, Processing included, with everything <see cref="DeleteJobAsync"/> removes,
    /// for tests that need a job that is no longer stored while a run still holds it. No transition is recorded: its
    /// continuations and its batch are left as they are.
    /// </summary>
    /// <returns>True when the job was stored.</returns>
    internal bool RemoveForTest(JobId jobId)
    {
        lock (_shared.Gate)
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
    /// Moves an enqueued job straight to Unroutable or Awaiting, the states no single operation ends in, for tests that
    /// need one. The job leaves its queue and, when unroutable, is parked under its name; it keeps its unique key, which
    /// both states hold. No transition is recorded, and its continuations and its batch are left as they are.
    /// </summary>
    /// <returns>True when the job was stored.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="state"/> is neither Unroutable nor Awaiting.</exception>
    /// <exception cref="InvalidOperationException">The job is not enqueued.</exception>
    internal bool SetStateForTest(JobId jobId, JobState state)
    {
        if (state is not (JobState.Unroutable or JobState.Awaiting))
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "Only Unroutable and Awaiting are set directly.");
        }

        lock (_shared.Gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return false;
            }

            if (job.State != JobState.Enqueued)
            {
                throw new InvalidOperationException($"Job {jobId} is {job.State}; only an enqueued job is moved directly.");
            }

            RemoveFromQueues(job);
            job.State = state;
            if (state == JobState.Unroutable)
            {
                AddUnroutable(job);
            }

            return true;
        }
    }

    /// <summary>
    /// Rewrites a stored job's creation time directly, for tests that read jobs by when they were created. Nothing else of
    /// the job changes.
    /// </summary>
    /// <returns>True when the job was stored.</returns>
    internal bool SetCreatedAtForTest(JobId jobId, DateTimeOffset createdAt)
    {
        lock (_shared.Gate)
        {
            if (_jobs.GetValueOrDefault(jobId) is not { } job)
            {
                return false;
            }

            job.CreatedAt = createdAt.ToUniversalTime();
            return true;
        }
    }

    /// <summary>
    /// Drops every stored occurrence of this namespace's recurring job, keeping their jobs, as no member of the store does:
    /// for tests of what a reader finds once an occurrence it would judge is gone.
    /// </summary>
    /// <returns>True when the recurring job had occurrences in this namespace.</returns>
    internal bool RemoveOccurrencesForTest(string recurringName)
    {
        lock (_shared.Gate)
        {
            _waitingNames.Remove(recurringName);
            return _occurrences.Remove(recurringName);
        }
    }

    /// <inheritdoc/>
    /// <remarks>The lines are kept on the job, so every removal of the job removes them.</remarks>
    public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobLogAppend.Validate(append, nameof(append));
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job)
            {
                return Task.FromResult(JobLogAppendOutcome.NotHeld);
            }

            if (!job.LogTruncated)
            {
                foreach (var line in append.Lines)
                {
                    var size = line.Size;
                    if (job.LogSize + size > append.Limit)
                    {
                        job.LogTruncated = true;
                        break;
                    }

                    job.LogLines.Add(Snapshot(line));
                    job.LogSize += size;
                }

                job.LogTruncated |= append.Truncated;
            }

            return Task.FromResult(job.LogTruncated ? JobLogAppendOutcome.Truncated : JobLogAppendOutcome.Appended);
        }
    }

    /// <inheritdoc/>
    public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId) is { } job
                ? new JobLog { Lines = job.LogLines.ToArray(), Truncated = job.LogTruncated, Size = job.LogSize }
                : null);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobProgress.Validate(fraction, message);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job)
            {
                return Task.FromResult(false);
            }

            job.Progress = new JobProgress { Fraction = fraction, Message = message, Attempt = job.Attempt, ReportedAt = Now() };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            return Task.FromResult(AddEntry(jobId, index, value));
        }
    }

    /// <inheritdoc/>
    public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        ArgumentNullException.ThrowIfNull(tag);
        if (JobTags.FindProblem(tag) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid. {problem} {JobTags.Shape}", nameof(tag));
        }

        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (FindHeld(jobId, leaseToken) is not { } job)
            {
                return Task.FromResult(false);
            }

            if (job.Tags.Contains(tag, StringComparer.Ordinal))
            {
                return Task.FromResult(true);
            }

            if (job.Tags.Count >= NewJob.MaxTagCount)
            {
                throw new ArgumentException(
                    $"Job {jobId} already carries {NewJob.MaxTagCount} tags, the most a job carries, so the tag was not added.", nameof(tag));
            }

            job.Tags = [.. job.Tags, tag];
            AddEntry(jobId, IJobIndex.TagIndex, tag);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ValidateEntry(index, value);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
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

        lock (_shared.Gate)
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

        lock (_shared.Gate)
        {
            return Task.FromResult(_index.TryGetValue((index, value), out var jobs) ? (long)jobs.Count : 0L);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct)
    {
        RequireThrottleKey(key);
        if (max is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(max));
        }

        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            int? current = _shared.ConcurrencyKeyMax.TryGetValue(key, out var set) ? set : null;
            if (current == max)
            {
                return Task.FromResult(false);
            }

            if (max is { } newMax)
            {
                _shared.ConcurrencyKeyMax[key] = newMax;
            }
            else
            {
                _shared.ConcurrencyKeyMax.Remove(key);
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct)
    {
        RequireThrottleKey(key);
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            if (_shared.RateLimits.GetValueOrDefault(key) == limit)
            {
                return Task.FromResult(false);
            }

            if (limit is null)
            {
                _shared.RateLimits.Remove(key);
                _shared.Starts.Remove(key);
            }
            else
            {
                _shared.RateLimits[key] = limit;
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_shared.Gate)
        {
            var settings = _shared.ConcurrencyKeyMax.Keys.Union(_shared.RateLimits.Keys, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(key => new ThrottleSettings
                {
                    Key = key,
                    ConcurrencyKeyMax = _shared.ConcurrencyKeyMax.TryGetValue(key, out var max) ? max : null,
                    RateLimit = _shared.RateLimits.GetValueOrDefault(key),
                })
                .ToArray();
            return Task.FromResult<IReadOnlyList<ThrottleSettings>>(settings);
        }
    }

    private DateTimeOffset Now() => _shared.TimeProvider.GetUtcNow().ToUniversalTime();

    private RecurringJobRecord StoreRecurring(RecurringJobRecord job)
    {
        var stored = job with { NextRunAt = job.NextRunAt?.ToUniversalTime(), Version = ++_shared.LastRecurringVersion };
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
    /// requested instead; a finished job is left as it is. A job cancelled at once takes its awaiting continuations with it,
    /// and moves its batch when it is a member.
    /// </summary>
    private JobCancellation Cancel(StoredJob job, DateTimeOffset now, string node, JobTransitionReason reason)
    {
        var previous = job.State;
        var changed = true;
        var continuations = ResolvedContinuations.None;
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
                continuations = Finished(job, now, node);
                break;
            default:
                changed = false;
                break;
        }

        return new JobCancellation(job.ToInfo(), previous, changed, continuations);
    }

    /// <summary>
    /// What the caller's write resolves for a job that has just succeeded, been dead-lettered or been cancelled: its
    /// awaiting continuations, and its batch when it is a member, by the rules of <see cref="IJobStore"/>'s remarks.
    /// </summary>
    private ResolvedContinuations Finished(StoredJob job, DateTimeOffset now, string node)
    {
        var resolution = new Resolution();
        ResolveContinuations(job, now, node, resolution);
        MoveBatchOf(job, now, node, resolution);
        return resolution.ToResult();
    }

    /// <summary>
    /// Resolves the awaiting continuations of a job that has just succeeded, been dead-lettered or been cancelled, in
    /// the caller's write, adding each one it moved to <paramref name="resolution"/>; a continuation cancelled takes its
    /// own awaiting continuations with it, all the way down.
    /// </summary>
    private void ResolveContinuations(StoredJob parent, DateTimeOffset now, string node, Resolution resolution)
    {
        // Breadth first, with no recursion, so a long chain cannot exhaust the stack; each level follows the one above.
        Queue<StoredJob>? cancelled = null;
        var next = parent;
        while (true)
        {
            if (_continuations.TryGetValue(next.Id, out var children))
            {
                // Kept in place: only the continuations that still await stay in the entry.
                var kept = 0;
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    if (child is not { State: JobState.Awaiting, Condition: { } condition })
                    {
                        continue;
                    }

                    if (ContinuationRules.Resolve(next.State, condition) is not { } outcome)
                    {
                        children[kept++] = child;
                        continue;
                    }

                    child.State = outcome.State;
                    if (outcome.State == JobState.Enqueued)
                    {
                        Enqueue(child, now);
                    }
                    else
                    {
                        (cancelled ??= new Queue<StoredJob>()).Enqueue(child);
                    }

                    child.Record(JobState.Awaiting, outcome.State, now, node, outcome.Reason);
                    resolution.Add(child);
                }

                children.RemoveRange(kept, children.Count - kept);
                if (kept == 0)
                {
                    _continuations.Remove(next.Id);
                }
            }

            if (cancelled is null || !cancelled.TryDequeue(out var below))
            {
                return;
            }

            next = below;
        }
    }

    /// <summary>
    /// Cancels the awaiting continuations of a job the caller's write is about to remove, with reason ParentRemoved, and
    /// those below them with ParentCancelled, so none is left awaiting a parent that is gone. Drops the job's entry of the
    /// continuations index.
    /// </summary>
    private void CancelOrphans(StoredJob parent, DateTimeOffset now, string node, Resolution resolution)
    {
        if (!_continuations.Remove(parent.Id, out var children))
        {
            return;
        }

        foreach (var child in children)
        {
            if (child.State == JobState.Awaiting)
            {
                CancelAwaiting(child, JobTransitionReason.ParentRemoved, now, node, resolution);
            }
        }
    }

    /// <summary>Cancels an awaiting continuation with the reason, and every awaiting continuation below it with ParentCancelled.</summary>
    private void CancelAwaiting(StoredJob continuation, JobTransitionReason reason, DateTimeOffset now, string node, Resolution resolution)
    {
        continuation.State = JobState.Cancelled;
        continuation.Record(JobState.Awaiting, JobState.Cancelled, now, node, reason);
        resolution.Add(continuation);
        ResolveContinuations(continuation, now, node, resolution);
    }

    /// <summary>Moves the batch the job is a member of, when it is one and the batch is stored, after the caller's write moved or removed it.</summary>
    private void MoveBatchOf(StoredJob job, DateTimeOffset now, string node, Resolution resolution)
    {
        if (BatchRules.IsMember(job.BatchId, job.Condition) && _batches.TryGetValue(job.BatchId!, out var batch))
        {
            MoveBatch(batch, now, node, resolution);
        }
    }

    /// <summary>
    /// Moves the batch by its stored members, as <see cref="BatchRules.Evaluate"/> decides, and enqueues the awaiting batch
    /// continuations its new state releases; does nothing when it stays.
    /// </summary>
    private void MoveBatch(StoredBatch batch, DateTimeOffset now, string node, Resolution resolution)
    {
        int succeeded = 0, unfinished = 0;
        foreach (var member in batch.Members)
        {
            if (member.State == JobState.Succeeded)
            {
                succeeded++;
            }
            else if (BatchRules.IsUnfinished(member.State))
            {
                unfinished++;
            }
        }

        if (BatchRules.Evaluate(batch.State, batch.MemberCount, succeeded, unfinished) is not { } next)
        {
            return;
        }

        batch.State = next;

        // Kept in place, as the continuations index is: only the continuations that still await stay in the list.
        var continuations = batch.Continuations;
        var kept = 0;
        for (var i = 0; i < continuations.Count; i++)
        {
            var continuation = continuations[i];
            if (continuation is not { State: JobState.Awaiting, Condition: { } condition })
            {
                continue;
            }

            if (BatchRules.Release(next, condition) is not { } reason)
            {
                continuations[kept++] = continuation;
                continue;
            }

            continuation.State = JobState.Enqueued;
            Enqueue(continuation, now);
            continuation.Record(JobState.Awaiting, JobState.Enqueued, now, node, reason);
            resolution.Add(continuation);
        }

        continuations.RemoveRange(kept, continuations.Count - kept);
        resolution.Add(batch.ToInfo());
    }

    /// <summary>
    /// Removes the batch with its stored members, each as <see cref="DeleteJobAsync"/> removes a job, and cancels the
    /// awaiting continuations of those members with ParentRemoved and its own awaiting batch continuations with
    /// BatchRemoved, in the caller's write.
    /// </summary>
    private BatchRemoval RemoveBatch(StoredBatch batch, DateTimeOffset now, string node)
    {
        var found = batch.ToInfo();
        var members = batch.Members.ConvertAll(member => member.ToInfo());
        var resolution = new Resolution();

        // First, so the removal of its members leaves its lists as they are.
        _batches.Remove(batch.Id);
        foreach (var member in batch.Members)
        {
            CancelOrphans(member, now, node, resolution);
        }

        foreach (var continuation in batch.Continuations)
        {
            if (continuation.State == JobState.Awaiting)
            {
                CancelAwaiting(continuation, JobTransitionReason.BatchRemoved, now, node, resolution);
            }
        }

        Remove(batch.Members);
        return new BatchRemoval(found, members, resolution.ToResult());
    }

    /// <summary>
    /// Whether a member of a batch that is open or completed, which retention keeps so the batch can still complete or
    /// succeed. A job whose batch is no longer stored is a member of nothing.
    /// </summary>
    private bool IsHeldByBatch(StoredJob job) =>
        BatchRules.IsMember(job.BatchId, job.Condition) &&
        _batches.TryGetValue(job.BatchId!, out var batch) &&
        batch.State != BatchState.Succeeded;

    /// <summary>Whether the job has been succeeded, cancelled or dead-lettered for longer than that state's retention.</summary>
    private static bool HasExpired(
        StoredJob job, DateTimeOffset now, TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention) =>
        job.State switch
        {
            JobState.Succeeded => now - job.EnteredStateAt > succeededRetention,
            JobState.Cancelled => now - job.EnteredStateAt > cancelledRetention,
            JobState.DeadLettered => now - job.EnteredStateAt > deadLetteredRetention,
            _ => false,
        };

    /// <summary>Puts a continuation in its parent's entry of the continuations index.</summary>
    private void AddContinuation(JobId parentId, StoredJob continuation)
    {
        if (!_continuations.TryGetValue(parentId, out var children))
        {
            children = [];
            _continuations.Add(parentId, children);
        }

        children.Add(continuation);
    }

    private static JobId IdOf(long value) => new(Digits(value));

    /// <summary>Whether <paramref name="id"/> has the form this store gives its jobs' ids: 19 digits.</summary>
    private static bool IsIdOfThisStore(JobId id) => id.Value.Length == 19 && id.Value.All(char.IsAsciiDigit);

    private static string Digits(long value) => value.ToString("D19", CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether an occurrence holds back a later one: it waits, or its job is unfinished. A job no longer stored, or
    /// Unroutable, holds nothing back.
    /// </summary>
    private bool IsInTheWay(StoredOccurrence occurrence) =>
        occurrence.State == RecurringOccurrenceState.Waiting ||
        (occurrence.JobId is { } id && _jobs.GetValueOrDefault(id) is { } job && IsUnfinished(job.State));

    /// <summary>Whether another namespace of the store holds a recurring job with the name.</summary>
    private bool IsRecurringNameHeldElsewhere(string name) =>
        _shared.Stores.Values.Any(store => store != this && store._recurring.ContainsKey(name));

    /// <summary>
    /// Records an outcome of one of this namespace's occurrences as the name's last. Outcomes are kept by name across the
    /// store, as the PostgreSQL store keeps them, so the name's outcome is the namespace's that recorded it last; but
    /// while another namespace holds the name, a late job of an occurrence this one created before it removed the name
    /// does not replace that namespace's outcome.
    /// </summary>
    private void RecordOutcome(string name, RecurringJobOutcome outcome)
    {
        if (!_shared.LastOutcomes.ContainsKey(name) || !IsRecurringNameHeldElsewhere(name))
        {
            _shared.LastOutcomes[name] = (_namespace, outcome);
        }
    }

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

        var created = new StoredOccurrence(++_shared.LastOccurrenceId, name, occurrence.ScheduledFor ?? now, occurrence.Job, RecordOutcome);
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
        _shared.NotificationLease is { } lease && lease.ExpiresAt >= now && (leaseToken is null || string.Equals(lease.Token, leaseToken, StringComparison.Ordinal))
            ? lease
            : null;

    /// <summary>
    /// Creates the delivery of a rule's firing for a subject, Suppressed as a duplicate while the subject cooldown is
    /// open, else Suppressed by the cap while the open rule cooldown is full, else Pending, opening the cooldowns.
    /// </summary>
    private NotificationDelivery CreateRuleDelivery(NotificationFiring firing, DateTimeOffset now, string node)
    {
        var cooldownEndsAt = Later(now, firing.Cooldown, "the cooldown");
        var subjectKey = (firing.Rule, firing.Subject);
        var ruleCooldown = _shared.LatestRuleCooldowns.GetValueOrDefault(firing.Rule) is { } latest && IsOpen(latest, now) ? latest : null;
        var duplicate = _shared.SubjectCooldowns.TryGetValue(subjectKey, out var opener) && IsOpen(opener, now);
        var capped = !duplicate && ruleCooldown is not null && ruleCooldown.CreatedPending.Count >= firing.MaxDeliveriesPerCooldown;
        var created = new NotificationDelivery
        {
            Id = ++_shared.LastDeliveryId,
            Rule = firing.Rule,
            Subject = firing.Subject,
            State = duplicate || capped ? NotificationDeliveryState.Suppressed : NotificationDeliveryState.Pending,
            IsCapped = capped,
            CreatedAt = now,
            UpdatedAt = now,
            Node = node,
            NextAttemptAt = now,
        };
        _shared.Deliveries.Add(created.Id, created);
        if (capped)
        {
            ruleCooldown!.Cap(firing.Subject);
        }
        else if (!duplicate)
        {
            if (ruleCooldown is null)
            {
                ruleCooldown = new RuleCooldown(++_shared.LastRuleCooldownId, firing.Rule, cooldownEndsAt);
                _shared.RuleCooldowns.Add(ruleCooldown.Id, ruleCooldown);
                _shared.LatestRuleCooldowns[firing.Rule] = ruleCooldown;
            }

            ruleCooldown.CreatedPending.Add(created.Id);
            _shared.SubjectCooldowns[subjectKey] = new SubjectCooldown(created.Id, cooldownEndsAt);
        }

        return created;
    }

    /// <summary>Creates the delivery of the evaluated rule's firing for a subject, and adds it to the evaluation's.</summary>
    private void Fire(Firing firing, string subject)
    {
        var rule = firing.Evaluation.Rule;
        firing.Deliveries.Add(CreateRuleDelivery(
            new NotificationFiring
            {
                Rule = rule.Name,
                Subject = subject,
                Cooldown = rule.Cooldown,
                MaxDeliveriesPerCooldown = firing.Evaluation.MaxDeliveriesPerCooldown,
            },
            firing.Now,
            firing.Node));
    }

    /// <summary>
    /// Fires the rule for the events of one log after the version's point, oldest first: reads at most MaxFirings events
    /// that <paramref name="isEvent"/> accepts, and for each that <paramref name="fires"/> accepts, whose job or record is
    /// still stored and that is not yet delivered for the rule's name, marks it delivered and creates its delivery. Moves
    /// the point past every event read, to the store's present when fewer than MaxFirings were read, and drops the events
    /// every version of the trigger has read past.
    /// </summary>
    /// <returns>Whether MaxFirings events were read, so more may wait.</returns>
    private bool FireLogged(
        Firing firing, RuleVersion version, List<AlertEvent> log, bool isStart, Func<AlertEvent, bool> isEvent, Func<AlertEvent, bool> fires)
    {
        var events = _shared.Events;
        var rule = firing.Evaluation.Rule;
        var after = isStart ? version.StartPosition : version.Position;
        var read = 0;
        var reached = after;
        for (var i = log.FindIndex(e => e.Position > after); i >= 0 && i < log.Count && read < firing.Evaluation.MaxFirings; i++)
        {
            var found = log[i];
            if (!isEvent(found))
            {
                continue;
            }

            read++;
            reached = found.Position;
            if (fires(found) && IsStored(found) && !events.Delivered.Contains((rule.Name, found.Key)))
            {
                // Marked only once the delivery exists, so a firing that throws leaves neither.
                Fire(firing, found.Subject);
                events.Delivered.Add((rule.Name, found.Key));
            }
        }

        var more = read == firing.Evaluation.MaxFirings;
        if (!more)
        {
            reached = events.LastPosition;
        }

        if (isStart)
        {
            version.StartPosition = reached;
            events.Prune(rule.Trigger, log, static v => v.StartPosition);
        }
        else
        {
            version.Position = reached;
            events.Prune(rule.Trigger, log, static v => v.Position);
        }

        return more;
    }

    /// <summary>
    /// Whether the job, or the record of missed instants, an event belongs to is still stored, and for an occurrence's
    /// start also the occurrence, without which PostgreSQL cannot judge it late either.
    /// </summary>
    private bool IsStored(AlertEvent found)
    {
        var store = _shared.Stores[found.Namespace];
        if (found.MissId is { } miss)
        {
            return store._misses.ContainsKey(miss);
        }

        return found.JobId is { } id && store._jobs.ContainsKey(id)
            && (found.OccurrenceId is not { } occurrenceId
                || (store._occurrences.TryGetValue(found.Subject, out var occurrences) && occurrences.Exists(o => o.Id == occurrenceId)));
    }

    /// <summary>
    /// Fires the rule for the nodes that went silent after the version's point: their latest heartbeat is at or before
    /// <paramref name="lostAt"/> and they recorded no clean stop after it; at most MaxFirings, by heartbeat and node id.
    /// </summary>
    /// <returns>Whether MaxFirings nodes were read, so more may wait.</returns>
    private bool FireLostNodes(Firing firing, RuleVersion version, DateTimeOffset lostAt)
    {
        var events = _shared.Events;
        var (at, after) = version.Nodes;
        var lost = _shared.Nodes.Values
            .Where(n => n.StoppedAt is null && n.LastHeartbeatAt <= lostAt
                && (n.LastHeartbeatAt > at || (n.LastHeartbeatAt == at && after is not null && string.CompareOrdinal(n.Node, after) > 0)))
            .OrderBy(n => n.LastHeartbeatAt)
            .ThenBy(n => n.Node, StringComparer.Ordinal)
            .Take(firing.Evaluation.MaxFirings)
            .ToList();
        foreach (var node in lost)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"node:{node.Node}@{node.LastHeartbeatAt.UtcTicks}");
            if (!events.Delivered.Contains((firing.Evaluation.Rule.Name, key)))
            {
                Fire(firing, node.Node);
                events.Delivered.Add((firing.Evaluation.Rule.Name, key));
            }
        }

        var more = lost.Count == firing.Evaluation.MaxFirings;
        if (more)
        {
            version.Nodes = (lost[^1].LastHeartbeatAt, lost[^1].Node);
        }
        else if (lostAt >= at)
        {
            version.Nodes = (lostAt, null);
        }

        return more;
    }

    /// <summary>
    /// Fires the rule for each subject its condition holds for now, in ordinal order, skipping one whose subject
    /// cooldown is open or that the cap already suppressed in the open rule cooldown; at most MaxFirings.
    /// </summary>
    /// <returns>Whether MaxFirings subjects were fired, so more may wait.</returns>
    private bool FireConditions(Firing firing)
    {
        var rule = firing.Evaluation.Rule;
        var subjects = rule.Trigger switch
        {
            NotificationTrigger.FailureRate => FailingJobNames(rule.Window!.Value, rule.Threshold!.Value, firing.Now),
            NotificationTrigger.QueueDepth => DeepQueues(rule.Threshold!.Value),
            NotificationTrigger.ThrottleStarved => StarvedThrottleKeys(rule.Tolerance!.Value, firing.Now),
            _ => LateRecurringJobs(rule.Tolerance!.Value, firing.Now),
        };

        var fired = 0;
        foreach (var subject in subjects.Order(StringComparer.Ordinal))
        {
            if (fired == firing.Evaluation.MaxFirings)
            {
                break;
            }

            if (IsHeldBack(rule.Name, subject, firing.Now))
            {
                continue;
            }

            Fire(firing, subject);
            fired++;
        }

        return fired == firing.Evaluation.MaxFirings;
    }

    /// <summary>Whether a condition records nothing for the subject now: its subject cooldown is open, or the cap already suppressed it.</summary>
    private bool IsHeldBack(string rule, string subject, DateTimeOffset now) =>
        (_shared.SubjectCooldowns.TryGetValue((rule, subject), out var opener) && IsOpen(opener, now))
        || (_shared.LatestRuleCooldowns.GetValueOrDefault(rule) is { } latest && IsOpen(latest, now) && latest.Capped(subject));

    /// <summary>
    /// The job names, in every namespace, whose failed attempts are more than <paramref name="threshold"/> of their ended
    /// attempts in the window before now; an attempt ends when its job succeeds or the attempt fails.
    /// </summary>
    private HashSet<string> FailingJobNames(TimeSpan window, double threshold, DateTimeOffset now)
    {
        var since = window < now - DateTimeOffset.MinValue ? now - window : DateTimeOffset.MinValue;
        var counts = new Dictionary<string, (long Ended, long Failed)>(StringComparer.Ordinal);
        foreach (var job in _shared.Stores.Values.SelectMany(store => store._jobs.Values))
        {
            foreach (var transition in job.History)
            {
                if (transition.At <= since || transition.At > now)
                {
                    continue;
                }

                var failed = NotificationEvaluation.FailedAttemptReasons.Contains(transition.Reason);
                if (failed || transition is { From: JobState.Processing, To: JobState.Succeeded })
                {
                    var (ended, failures) = counts.GetValueOrDefault(job.Name);
                    counts[job.Name] = (ended + 1, failures + (failed ? 1 : 0));
                }
            }
        }

        return counts.Where(c => (double)c.Value.Failed / c.Value.Ended > threshold).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The queues with more Enqueued jobs than <paramref name="threshold"/>, counted over every namespace.</summary>
    private HashSet<string> DeepQueues(double threshold)
    {
        var depths = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (queue, waiting) in _shared.Stores.Values.SelectMany(store => store._enqueued))
        {
            depths[queue] = depths.GetValueOrDefault(queue) + waiting.Count;
        }

        return depths.Where(d => d.Value > threshold).Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The throttle keys at their limit now that hold back a job, in a queue that is not paused, Enqueued for longer than
    /// <paramref name="tolerance"/>; none while the maintenance pause is on.
    /// </summary>
    private HashSet<string> StarvedThrottleKeys(TimeSpan tolerance, DateTimeOffset now)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (_shared.Maintenance)
        {
            return keys;
        }

        var throttles = new ThrottleCounts(this, now, claim: null);
        foreach (var store in _shared.Stores.Values)
        {
            foreach (var (queue, waiting) in store._enqueued)
            {
                if (_shared.Queues.GetValueOrDefault(queue) is { IsPaused: true })
                {
                    continue;
                }

                foreach (var entry in waiting)
                {
                    var job = store._jobs[entry.Id];
                    if (now - job.EnqueuedAt <= tolerance)
                    {
                        continue;
                    }

                    if (job.ConcurrencyKey is { } concurrencyKey && !throttles.AdmitsKey(job))
                    {
                        keys.Add(concurrencyKey);
                    }

                    if (job.RateLimitKey is { } rateLimitKey && !throttles.AdmitsRate(job))
                    {
                        keys.Add(rateLimitKey);
                    }
                }
            }
        }

        return keys;
    }

    /// <summary>
    /// The recurring jobs, in every namespace, that are active and whose next run is due more than
    /// <paramref name="tolerance"/> before now, and the ones with a waiting occurrence due that long before now.
    /// </summary>
    private HashSet<string> LateRecurringJobs(TimeSpan tolerance, DateTimeOffset now)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var store in _shared.Stores.Values)
        {
            foreach (var job in store._recurring.Values)
            {
                if (job is { State: RecurringJobState.Active, NextRunAt: { } next } && now - next > tolerance)
                {
                    names.Add(job.Name);
                }
            }

            foreach (var (name, occurrences) in store._occurrences)
            {
                if (occurrences.Exists(o => o.State == RecurringOccurrenceState.Waiting && now - o.ScheduledFor > tolerance))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    /// <summary>Logs the events a change of a job's state is, for the rule versions that read them.</summary>
    private void Recorded(StoredJob job, JobTransition transition)
    {
        var events = _shared.Events;
        if (transition.To == JobState.DeadLettered)
        {
            events.Add(NotificationTrigger.DeadLettered, events.DeadLetters, position =>
                new AlertEvent(position, _namespace, string.Create(CultureInfo.InvariantCulture, $"dead-letter:{position}"), job.Id.Value)
                {
                    JobId = job.Id,
                });
        }

        if (NotificationEvaluation.FailedAttemptReasons.Contains(transition.Reason))
        {
            events.Add(NotificationTrigger.RepeatedFailures, events.FailedAttempts, position =>
                new AlertEvent(position, _namespace, string.Create(CultureInfo.InvariantCulture, $"failure:{position}"), job.Id.Value)
                {
                    JobId = job.Id,
                    Attempt = job.Attempt,
                });
        }

        if (transition.From is null && job.Occurrence is { } occurrence)
        {
            events.Add(NotificationTrigger.RecurringLate, events.OccurrenceStarts, position =>
                new AlertEvent(position, _namespace, string.Create(CultureInfo.InvariantCulture, $"start:{occurrence.Id}"), occurrence.RecurringJobName)
                {
                    JobId = job.Id,
                    OccurrenceId = occurrence.Id,
                    Lateness = transition.At - occurrence.ScheduledFor,
                });
        }
    }

    /// <summary>Whether a subject cooldown is open: its opener is pending, or sent and its end is after now.</summary>
    private bool IsOpen(SubjectCooldown cooldown, DateTimeOffset now) =>
        _shared.Deliveries.GetValueOrDefault(cooldown.Opener)?.State switch
        {
            NotificationDeliveryState.Pending => true,
            NotificationDeliveryState.Sent => now < cooldown.EndsAt,
            _ => false,
        };

    /// <summary>Whether a rule cooldown is open: its end is after now, or a delivery created Pending in it is still pending.</summary>
    private bool IsOpen(RuleCooldown cooldown, DateTimeOffset now) =>
        now < cooldown.EndsAt
        || cooldown.CreatedPending.Exists(id => _shared.Deliveries.GetValueOrDefault(id)?.State == NotificationDeliveryState.Pending);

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

    /// <summary>
    /// Stores the job with a new id. A continuation is given its <paramref name="condition"/> and, for a chain step, the
    /// <paramref name="parentId"/> the store chose in place of the request's; a batch's job is given its
    /// <paramref name="batchId"/>.
    /// </summary>
    private StoredJob Insert(
        NewJob job,
        JobState state,
        DateTimeOffset now,
        DateTimeOffset? scheduledAt,
        DateTimeOffset? retryAt,
        ContinuationCondition? condition = null,
        JobId? parentId = null,
        string? batchId = null)
    {
        var id = IdOf(++_shared.LastId);
        var parent = parentId ?? job.ParentId;

        // A continuation carries the correlation id of the job it continues, which is stored when it is inserted: a chain
        // inserts its steps in order. A batch continuation continues no job.
        var continued = condition is { } given && ContinuationRules.IsJobCondition(given) && parent is { } continuedId
            ? _jobs.GetValueOrDefault(continuedId)
            : null;
        var stored = new StoredJob(id, job, now, Recorded)
        {
            State = state,
            ScheduledAt = scheduledAt,
            RetryAt = retryAt,
            ParentId = parent,
            Condition = condition,
            BatchId = batchId,
            CorrelationId = continued?.CorrelationId ?? job.CorrelationId,
            Tags = job.Tags,
            Parameters = job.Parameters,
        };
        _jobs.Add(id, stored);
        foreach (var tag in job.Tags)
        {
            AddEntry(id, IJobIndex.TagIndex, tag);
        }

        if (stored.CorrelationId is { } correlationId)
        {
            AddEntry(id, IJobIndex.CorrelationIdIndex, correlationId);
        }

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

        job.EnqueueOrder = ++_shared.LastEnqueueOrder;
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
    /// Removes the jobs with everything they hold: their history, parameters and log lines go with their records, and
    /// their index entries, their places in their states' sets, their unique keys and their places in their batches are
    /// taken here. The caller cancels their awaiting continuations first.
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

            _continuations.Remove(job.Id);
            if (job is { Condition: not null, ParentId: { } parentId } && _continuations.TryGetValue(parentId, out var siblings) &&
                siblings.Remove(job) && siblings.Count == 0)
            {
                _continuations.Remove(parentId);
            }

            if (job.BatchId is { } batchId && _batches.TryGetValue(batchId, out var batch))
            {
                (job.Condition is null ? batch.Members : batch.Continuations).Remove(job);
            }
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

    /// <summary>
    /// Claims a waiting job for the node: under the caller's lock, once the processing controls and throttles admitted it.
    /// Records a start for the job's rate-limit key while the key has a rate limit.
    /// </summary>
    private ClaimedJob Claim(SortedSet<WaitingJob> waiting, WaitingJob entry, string node, TimeSpan leaseDuration, DateTimeOffset now)
    {
        var expiresAt = Later(now, leaseDuration);
        var job = _jobs[entry.Id];
        RemoveEnqueued(job.Queue, waiting, entry);
        job.State = JobState.Processing;
        job.Attempt++;
        job.LeaseOwner = node;
        job.LeaseToken = (++_shared.LastLeaseToken).ToString("D19", CultureInfo.InvariantCulture);
        job.LeaseExpiresAt = expiresAt;
        job.ClaimsByToken.Add(job.LeaseToken, job.History.Count);
        job.Record(JobState.Enqueued, JobState.Processing, now, node, JobTransitionReason.Claimed);
        if (job.RateLimitKey is { } key && _shared.RateLimits.TryGetValue(key, out var limit))
        {
            RecordStart(key, limit, now);
        }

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

    /// <summary>
    /// Whether the queue is active and below its concurrency limit, counting every node's processing jobs, of every
    /// namespace, since queues are shared by name.
    /// </summary>
    private bool AdmitsClaim(string queue)
    {
        if (!_shared.Queues.TryGetValue(queue, out var settings))
        {
            return true;
        }

        if (settings.IsPaused)
        {
            return false;
        }

        // Counted, not kept: no later change of state can then leave a count behind.
        return settings.ConcurrencyLimit is not { } limit
            || _shared.Stores.Values.Sum(store => store._jobs.Values.Count(job => job.State == JobState.Processing && job.Queue == queue)) < limit;
    }

    /// <summary>Records a start of the key and keeps only its latest Limit starts.</summary>
    private void RecordStart(string key, RateLimit limit, DateTimeOffset at)
    {
        if (!_shared.Starts.TryGetValue(key, out var starts))
        {
            starts = [];
            _shared.Starts.Add(key, starts);
        }

        starts.Insert(FirstAtOrAfter(starts, at + TimeSpan.FromTicks(1)), at);
        if (starts.Count > limit.Limit)
        {
            starts.RemoveRange(0, starts.Count - limit.Limit);
        }
    }

    /// <summary>The index of the first of the ordered times that is not earlier than <paramref name="at"/>.</summary>
    private static int FirstAtOrAfter(List<DateTimeOffset> times, DateTimeOffset at)
    {
        int low = 0, high = times.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (times[middle] < at)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static void RequireThrottleKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (NewJob.FindIdentifierProblem(key, NewJob.MaxThrottleKeyLength) is { } problem)
        {
            throw new ArgumentException($"The key is not valid. {problem}", nameof(key));
        }
    }

    private void SetQueue(string queue, bool paused, int? limit)
    {
        if (!paused && limit is null)
        {
            _shared.Queues.Remove(queue);
        }
        else
        {
            _shared.Queues[queue] = new QueueSettings { Name = queue, IsPaused = paused, ConcurrencyLimit = limit };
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

    /// <summary>Files the job under the index and value, in the caller's write; false when it already was.</summary>
    private bool AddEntry(JobId jobId, string index, string value)
    {
        if (!_index.TryGetValue((index, value), out var jobs))
        {
            jobs = new SortedSet<JobId>(ByValue);
            _index.Add((index, value), jobs);
        }

        return jobs.Add(jobId);
    }

    /// <summary>The line with a copy of its properties, so a list the caller keeps changing cannot change the stored line.</summary>
    private static JobLogLine Snapshot(JobLogLine line) => new()
    {
        At = line.At,
        Level = line.Level,
        Category = line.Category,
        Message = line.Message,
        Properties = line.Properties.Count == 0 ? [] : line.Properties.ToArray(),
        Exception = line.Exception,
        Attempt = line.Attempt,
    };

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }

    /// <summary>
    /// A job as the store holds it; only code under the store's lock touches it. Each change of its state is also passed
    /// to <paramref name="recorded"/>, its store's.
    /// </summary>
    private sealed class StoredJob(JobId id, NewJob job, DateTimeOffset createdAt, Action<StoredJob, JobTransition> recorded)
    {
        public JobId Id { get; } = id;

        public string Name { get; } = job.Name;

        public string Queue { get; } = job.Queue;

        public int Priority { get; } = job.Priority;

        public int MaxAttempts { get; } = job.MaxAttempts;

        public string? UniqueKey { get; } = job.UniqueKey;

        public string? ConcurrencyKey { get; } = job.ConcurrencyKey;

        public string? RateLimitKey { get; } = job.RateLimitKey;

        public bool IsLongRunning { get; } = job.IsLongRunning;

        public DateTimeOffset CreatedAt { get; set; } = createdAt;

        public JobId? ParentId { get; init; }

        /// <summary>Which outcome of its parent releases the job, for a continuation; null for any other job.</summary>
        public ContinuationCondition? Condition { get; init; }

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

        /// <summary>The job's tags, replaced, never changed, so a JobInfo read before a tag was added keeps its list.</summary>
        public IReadOnlyList<string> Tags { get; set; } = JobTags.None;

        public string? CorrelationId { get; init; }

        // What the last success stored; cleared by a requeue.
        public StoredResult? Result { get; set; }

        public List<JobTransition> History { get; } = [];

        /// <summary>When the job entered its state: its latest transition, or its creation for a job inserted without one.</summary>
        public DateTimeOffset EnteredStateAt => History.Count > 0 ? History[^1].At : CreatedAt;

        /// <summary>The captured log's lines, each a copy no caller holds, so a JobLog can share them.</summary>
        public List<JobLogLine> LogLines { get; } = [];

        /// <summary>The sum of <see cref="LogLines"/>' sizes.</summary>
        public long LogSize { get; set; }

        public bool LogTruncated { get; set; }

        public JobProgress? Progress { get; set; }

        /// <summary>The batch the job is a member of or, for a batch continuation, the batch it continues; null for none.</summary>
        public string? BatchId { get; init; }

        /// <summary>The index in <see cref="History"/> of the Claimed transition each lease token started.</summary>
        public Dictionary<string, int> ClaimsByToken { get; } = new(StringComparer.Ordinal);

        /// <summary>The occurrence that enqueued the job; null for a job created any other way.</summary>
        public StoredOccurrence? Occurrence { get; set; }

        // Every change of state comes through here, so an occurrence's job records its outcome in the same write.
        public void Record(JobState? from, JobState to, DateTimeOffset at, string node, JobTransitionReason reason, JobFailure? failure = null)
        {
            var transition = new JobTransition { From = from, To = to, At = at, Node = node, Reason = reason, Failure = failure };
            History.Add(transition);
            Occurrence?.JobEntered(to, Id, at);
            recorded(this, transition);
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
            Progress = Progress,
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
            ConcurrencyKey = ConcurrencyKey,
            RateLimitKey = RateLimitKey,
            IsLongRunning = IsLongRunning,
            LeaseOwner = LeaseOwner,
            LeaseExpiresAt = LeaseExpiresAt,
            CancellationRequested = CancellationRequested,
            ParentId = ParentId,
            ContinuationCondition = Condition,
            BatchId = BatchId,
            TraceParent = job.TraceParent,
            TraceState = job.TraceState,
            Parameters = Parameters,
            Tags = Tags,
            CorrelationId = CorrelationId,
            Progress = Progress,
        };
    }

    /// <summary>A batch as the store holds it; only code under the store's lock touches it.</summary>
    private sealed class StoredBatch(string id, string name, int memberCount, DateTimeOffset createdAt)
    {
        public string Id { get; } = id;

        public string Name { get; } = name;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        /// <summary>How many members it was created with; only a test's insert adds to it.</summary>
        public int MemberCount { get; set; } = memberCount;

        public BatchState State { get; set; }

        /// <summary>Its members that are still stored, in id order.</summary>
        public List<StoredJob> Members { get; } = [];

        /// <summary>Its batch continuations; one that no longer awaits may be dropped, as the continuations index drops them.</summary>
        public List<StoredJob> Continuations { get; } = [];

        public BatchInfo ToInfo() => new() { Id = Id, Name = Name, State = State, CreatedAt = CreatedAt, MemberCount = MemberCount };
    }

    /// <summary>What one write resolved, gathered as it goes, so a write that moves several jobs or batches lists them all.</summary>
    private sealed class Resolution
    {
        private List<JobInfo>? _jobs;
        private List<BatchInfo>? _batches;

        public void Add(StoredJob continuation) => (_jobs ??= []).Add(continuation.ToInfo());

        public void Add(BatchInfo batch) => (_batches ??= []).Add(batch);

        public ResolvedContinuations ToResult() =>
            _jobs is null && _batches is null ? ResolvedContinuations.None : new ResolvedContinuations(_jobs ?? [], _batches);
    }

    /// <summary>
    /// What one claim reads of the throttles, under the store's lock: counted, not kept, so no later change of state can
    /// leave a count behind, and each count is made at most once per claim, when a candidate first needs it. A claim by
    /// id has no <paramref name="claim"/>, and so no LongRunning limit.
    /// </summary>
    private sealed class ThrottleCounts(InMemoryJobStore store, DateTimeOffset now, JobClaim? claim)
    {
        private Dictionary<string, int>? _holders;
        private Dictionary<string, bool>? _rateAdmits;
        private int? _longRunning;

        /// <summary>Whether the job's concurrency key, its rate limit and the claim's LongRunning limit all admit it.</summary>
        public bool Admit(StoredJob job) =>
            AdmitsKey(job) && AdmitsRate(job)
            && (!job.IsLongRunning || claim?.LongRunningLimit is not { } limit || LongRunning(claim.Node) < limit);

        /// <summary>Whether fewer jobs with the job's concurrency key are processing than the key's Max, if it has a key.</summary>
        public bool AdmitsKey(StoredJob job) =>
            job.ConcurrencyKey is not { } key || Holders(key) < store._shared.ConcurrencyKeyMax.GetValueOrDefault(key, 1);

        /// <summary>Whether the job's rate-limit key, if it has one with a rate limit, has a start left in the window.</summary>
        public bool AdmitsRate(StoredJob job) => job.RateLimitKey is not { } key || RateAdmits(key);

        private int Holders(string key)
        {
            if (_holders is null)
            {
                // Every namespace's jobs: a key's Max holds across the store, as throttles are shared by name.
                _holders = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var job in store._shared.Stores.Values.SelectMany(view => view._jobs.Values))
                {
                    if (job is { State: JobState.Processing, ConcurrencyKey: { } held })
                    {
                        _holders[held] = _holders.GetValueOrDefault(held) + 1;
                    }
                }
            }

            return _holders.GetValueOrDefault(key);
        }

        private bool RateAdmits(string key)
        {
            _rateAdmits ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            if (!_rateAdmits.TryGetValue(key, out var admits))
            {
                admits = !store._shared.RateLimits.TryGetValue(key, out var limit)
                    || !store._shared.Starts.TryGetValue(key, out var starts)
                    || starts.Count - FirstAtOrAfter(starts, limit.WindowStart(now)) < limit.Limit;
                _rateAdmits.Add(key, admits);
            }

            return admits;
        }

        private int LongRunning(string node) =>
            _longRunning ??= store._jobs.Values.Count(job =>
                job is { State: JobState.Processing, IsLongRunning: true } && string.Equals(job.LeaseOwner, node, StringComparison.Ordinal));
    }

    /// <summary>
    /// An occurrence as the store holds it; only code under the store's lock touches it. It records its own outcomes
    /// through <paramref name="recordOutcome"/>, its store's.
    /// </summary>
    private sealed class StoredOccurrence(
        long id, string recurringJobName, DateTimeOffset scheduledFor, NewJob job, Action<string, RecurringJobOutcome> recordOutcome)
    {
        // Kept only until the occurrence starts: a waiting occurrence enqueues the job it was created with.
        private NewJob? _job = job;

        public long Id { get; } = id;

        public string RecurringJobName => recurringJobName;

        public DateTimeOffset ScheduledFor => scheduledFor;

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
            recordOutcome(recurringJobName, new RecurringJobOutcome
            {
                Kind = RecurringJobOutcomeKind.Skipped, OccurrenceId = Id, ScheduledFor = scheduledFor, SkipReason = reason, At = at,
            });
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
                recordOutcome(recurringJobName, new RecurringJobOutcome
                {
                    Kind = outcome, OccurrenceId = Id, ScheduledFor = scheduledFor, JobId = jobId, At = at,
                });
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

    /// <summary>The subject cooldown a delivery created Pending by a rule's firing opened, and when its length ends.</summary>
    private readonly record struct SubjectCooldown(long Opener, DateTimeOffset EndsAt);

    /// <summary>
    /// A rule cooldown: when its length ends, the deliveries created Pending in it, which its cap counts, and what its cap
    /// suppressed, for its digest.
    /// </summary>
    private sealed class RuleCooldown(long id, string rule, DateTimeOffset endsAt)
    {
        private readonly HashSet<string> _cappedSeen = new(StringComparer.Ordinal);

        public long Id { get; } = id;

        public string Rule { get; } = rule;

        public DateTimeOffset EndsAt { get; } = endsAt;

        public List<long> CreatedPending { get; } = [];

        /// <summary>The distinct subjects of the deliveries its cap suppressed, in the order each was first suppressed.</summary>
        public List<string> CappedSubjects { get; } = [];

        /// <summary>How many deliveries its cap suppressed.</summary>
        public int CappedDeliveries { get; private set; }

        /// <summary>Whether its cap suppressed a delivery for the subject.</summary>
        public bool Capped(string subject) => _cappedSeen.Contains(subject);

        /// <summary>Counts a delivery its cap suppressed, for the subject given.</summary>
        public void Cap(string subject)
        {
            CappedDeliveries++;
            if (_cappedSeen.Add(subject))
            {
                CappedSubjects.Add(subject);
            }
        }
    }

    private static ApiKeyInfo WithState(ApiKeyInfo key, ApiKeyState state) => new()
    {
        Name = key.Name,
        Scope = key.Scope,
        KeyHash = key.KeyHash,
        CreatedBy = key.CreatedBy,
        Dashboard = key.Dashboard,
        CreatedAt = key.CreatedAt,
        ExpiresAt = key.ExpiresAt,
        State = state,
    };

    /// <summary>
    /// What every namespace of one store shares: the lock, the clock, the counters, and the state kept by name across
    /// the store, such as queue settings, the maintenance pause, throttles, nodes and notifications. Only code under
    /// <see cref="Gate"/> touches it.
    /// </summary>
    private sealed class SharedState
    {
        public SharedState(TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            TimeProvider = timeProvider;
        }

        public object Gate { get; } = new();

        public TimeProvider TimeProvider { get; }

        /// <summary>
        /// The store of each namespace, created on its first use; the default namespace's is the constructed one.
        /// </summary>
        public Dictionary<string, InMemoryJobStore> Stores { get; } = new(StringComparer.Ordinal);

        // Only the queues that are paused or limited.
        public Dictionary<string, QueueSettings> Queues { get; } = new(StringComparer.Ordinal);

        // Every namespace's nodes by node id, each recording its namespace.
        public Dictionary<string, NodeRecord> Nodes { get; } = new(StringComparer.Ordinal);

        // Every notification delivery by id.
        public SortedList<long, NotificationDelivery> Deliveries { get; } = [];

        // The latest subject cooldown of each rule and subject, compared ordinally; only the latest can be open, since a
        // firing opens one only when none is open.
        public Dictionary<(string Rule, string Subject), SubjectCooldown> SubjectCooldowns { get; } = [];

        // The rule cooldowns not yet ended by a digest pass, by id; ended ones wait there for their digest.
        public SortedList<long, RuleCooldown> RuleCooldowns { get; } = [];

        // The latest rule cooldown of each rule, the only one that can be open, until a digest pass ends it.
        public Dictionary<string, RuleCooldown> LatestRuleCooldowns { get; } = new(StringComparer.Ordinal);

        // Only the concurrency keys with a Max set, and the rate-limit keys with a rate limit.
        public Dictionary<string, int> ConcurrencyKeyMax { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, RateLimit> RateLimits { get; } = new(StringComparer.Ordinal);

        // The latest starts of each rate-limited key, earliest first, at most its Limit of them: at a recorded start fewer
        // than Limit lie in the window, so every start in the window is among the latest Limit, whatever the window.
        public Dictionary<string, List<DateTimeOffset>> Starts { get; } = new(StringComparer.Ordinal);

        // The outcome last recorded for each recurring job name, with the namespace that recorded it; written by the
        // occurrences themselves (RecordOutcome).
        public Dictionary<string, (string Namespace, RecurringJobOutcome Outcome)> LastOutcomes { get; } = new(StringComparer.Ordinal);

        public NotificationLease? NotificationLease { get; set; }

        public NotificationRuleSet? NotificationRules { get; set; }

        public long LastDeliveryId { get; set; }

        public long LastRuleCooldownId { get; set; }

        // One counter for every namespace's jobs, so an id never repeats across namespaces.
        public long LastId { get; set; }

        public long LastBatchId { get; set; }

        public long LastOccurrenceId { get; set; }

        public long LastMissId { get; set; }

        public long LastLeaseToken { get; set; }

        public long LastEnqueueOrder { get; set; }

        public long LastRecurringVersion { get; set; }

        // One counter for every namespace's launches, so a namespace's next launch id is above all of its earlier ones.
        public long LastLaunchId { get; set; }

        public bool Maintenance { get; set; }

        public AlertEvents Events { get; } = new();
    }

    /// <summary>
    /// What rule evaluations find their events in, across every namespace: the rule versions with the point each reached,
    /// the events delivered per rule name, and the events themselves at store-wide positions. An event is logged only while
    /// a version of a trigger that reads it is recorded, and dropped once every such version has read past it. Only code
    /// under the store's lock touches it.
    /// </summary>
    private sealed class AlertEvents
    {
        // The triggers some recorded version reads events of; versions are never removed, so neither is a trigger.
        private readonly HashSet<NotificationTrigger> _watched = [];

        public Dictionary<RuleVersionKey, RuleVersion> Versions { get; } = [];

        // The events delivered, by rule name and event key, both compared ordinally.
        public HashSet<(string Rule, string Event)> Delivered { get; } = [];

        // The latest position given to an event: the store's present for a version that starts.
        public long LastPosition { get; private set; }

        public List<AlertEvent> DeadLetters { get; } = [];

        public List<AlertEvent> FailedAttempts { get; } = [];

        public List<AlertEvent> Misses { get; } = [];

        public List<AlertEvent> OccurrenceStarts { get; } = [];

        public bool Watches(NotificationTrigger trigger) => _watched.Contains(trigger);

        public void Watch(NotificationTrigger trigger) => _watched.Add(trigger);

        /// <summary>Logs an event at the next position, if a version reads <paramref name="trigger"/>'s events.</summary>
        public void Add(NotificationTrigger trigger, List<AlertEvent> log, Func<long, AlertEvent> create)
        {
            if (_watched.Contains(trigger))
            {
                log.Add(create(++LastPosition));
            }
        }

        /// <summary>Drops the events every version of the trigger has read past, with the cursor <paramref name="reached"/> reads.</summary>
        public void Prune(NotificationTrigger trigger, List<AlertEvent> log, Func<RuleVersion, long> reached)
        {
            var oldest = Versions.Where(v => v.Key.Trigger == trigger).Min(v => reached(v.Value));
            var read = log.FindIndex(e => e.Position > oldest);
            log.RemoveRange(0, read < 0 ? log.Count : read);
        }
    }

    /// <summary>One evaluation in progress: the rule and settings, the lease holder, the store's time, and the deliveries it created.</summary>
    private readonly record struct Firing(NotificationEvaluation Evaluation, string Node, DateTimeOffset Now, List<NotificationDelivery> Deliveries);

    /// <summary>A rule's name and event settings, which identify one version of it; compared exactly, the name ordinally.</summary>
    private readonly record struct RuleVersionKey(string Rule, NotificationTrigger Trigger, double? Threshold, TimeSpan? Tolerance);

    /// <summary>How far one rule version has read: its events, its occurrence starts, and its lost nodes.</summary>
    private sealed class RuleVersion(long position, DateTimeOffset nodesAt)
    {
        public long Position { get; set; } = position;

        public long StartPosition { get; set; } = position;

        // The latest heartbeat read and its node, or every node at that heartbeat when the node is null.
        public (DateTimeOffset At, string? Node) Nodes { get; set; } = (nodesAt, null);
    }

    /// <summary>
    /// One event a rule may alert: its position, the namespace and job (or recurring miss) it belongs to, so an event
    /// whose job or record was removed is skipped, its key, unique per kind, and what decides whether it fires.
    /// </summary>
    private sealed record AlertEvent(long Position, string Namespace, string Key, string Subject)
    {
        public JobId? JobId { get; init; }

        public long? MissId { get; init; }

        public long? OccurrenceId { get; init; }

        public int Attempt { get; init; }

        public TimeSpan Lateness { get; init; }
    }
}
