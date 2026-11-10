using System.Collections.Frozen;
using System.Globalization;

namespace Bellhop;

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
/// Job ids and lease tokens are per-instance counters written as 19 digits, so the ordinal order of job ids is the
/// order the jobs were created in. It reports none of the optional <see cref="StoreCapabilities"/>.
/// </para>
/// <para>
/// Every call completes synchronously under one lock, so each is atomic and calls from several threads are safe.
/// </para>
/// </remarks>
public sealed class InMemoryJobStore : IJobStore
{
    private static readonly Comparer<JobId> ByValue =
        Comparer<JobId>.Create((x, y) => string.CompareOrdinal(x.Value, y.Value));

    // The earliest due time first; ids break ties in creation order.
    private static readonly Comparer<(DateTimeOffset Due, JobId Id)> ByDueTime =
        Comparer<(DateTimeOffset Due, JobId Id)>.Create((x, y) =>
        {
            var byTime = x.Due.CompareTo(y.Due);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Id.Value, y.Id.Value);
        });

    private const int SchemaVersion = 1;

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<(string Index, string Value), SortedSet<JobId>> _index = [];
    private readonly Dictionary<JobId, StoredJob> _jobs = [];

    // Scheduled jobs by scheduledAt and failed jobs by retryAt: exactly the jobs promotion can move.
    private readonly SortedSet<(DateTimeOffset Due, JobId Id)> _due = new(ByDueTime);

    // Enqueued jobs by queue, oldest first: exactly the jobs a claim can take.
    private readonly Dictionary<string, SortedSet<JobId>> _enqueued = new(StringComparer.Ordinal);
    private long _lastId;
    private long _lastLeaseToken;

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
    /// <remarks>Applies nothing: the in-memory store always has the expected schema.</remarks>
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
    public Task<JobId> CreateJobAsync(NewJob job, string node, CancellationToken ct)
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

            var state = scheduledAt > now ? JobState.Scheduled : JobState.Enqueued;
            var stored = Insert(job, state, now, scheduledAt, retryAt: null);
            stored.Record(null, state, now, node, JobTransitionReason.Created);
            return Task.FromResult(stored.Id);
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
                Enqueue(job);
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
            foreach (var queue in claim.Queues)
            {
                if (!_enqueued.TryGetValue(queue, out var waiting))
                {
                    continue;
                }

                var id = waiting.FirstOrDefault(candidate => claim.Names.Contains(_jobs[candidate].Name));
                if (id is null)
                {
                    continue;
                }

                var now = Now();
                var expiresAt = Later(now, claim.LeaseDuration);
                RemoveEnqueued(queue, waiting, id);
                var job = _jobs[id];
                job.State = JobState.Processing;
                job.Attempt++;
                job.LeaseOwner = claim.Node;
                job.LeaseToken = (++_lastLeaseToken).ToString("D19", CultureInfo.InvariantCulture);
                job.LeaseExpiresAt = expiresAt;
                job.Record(JobState.Enqueued, JobState.Processing, now, claim.Node, JobTransitionReason.Claimed);
                return Task.FromResult<ClaimedJob?>(new ClaimedJob(job.ToInfo(), job.LeaseToken));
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
    public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobTransition>?>(_jobs.GetValueOrDefault(jobId)?.History.ToArray());
        }
    }

    /// <summary>
    /// Writes a job in any state directly, for tests that need a state no operation produces yet, such as a failed job
    /// waiting for its retry, or a job left with the attempt and lease token of an earlier run. Scheduled and failed
    /// jobs become due at <paramref name="scheduledAt"/> and <paramref name="retryAt"/>. No transition is recorded.
    /// </summary>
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
            var stored = Insert(job, state, Now(), scheduledAt?.ToUniversalTime(), retryAt?.ToUniversalTime());
            stored.Attempt = attempt;
            stored.LeaseToken = leaseToken;
            stored.Parameters = copied ?? stored.Parameters;
            return stored.Id;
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

    private static DateTimeOffset Later(DateTimeOffset now, TimeSpan duration) =>
        duration > DateTimeOffset.MaxValue - now
            ? throw new ArgumentOutOfRangeException(
                nameof(duration), duration, $"The store's time {now:O} plus the lease duration is not a representable time.")
            : now + duration;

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
            Enqueue(stored);
        }

        return stored;
    }

    private void Enqueue(StoredJob job)
    {
        if (!_enqueued.TryGetValue(job.Queue, out var waiting))
        {
            waiting = new SortedSet<JobId>(ByValue);
            _enqueued.Add(job.Queue, waiting);
        }

        waiting.Add(job.Id);
    }

    private void RemoveEnqueued(string queue, SortedSet<JobId> waiting, JobId id)
    {
        waiting.Remove(id);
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

        public JobState State { get; set; }

        public DateTimeOffset? ScheduledAt { get; init; }

        public DateTimeOffset? RetryAt { get; set; }

        public int Attempt { get; set; }

        public string? LeaseOwner { get; set; }

        public string? LeaseToken { get; set; }

        public DateTimeOffset? LeaseExpiresAt { get; set; }

        public IReadOnlyDictionary<string, string> Parameters { get; set; } = JobParameters.None;

        public List<JobTransition> History { get; } = [];

        public void Record(JobState? from, JobState to, DateTimeOffset at, string node, JobTransitionReason reason) =>
            History.Add(new JobTransition { From = from, To = to, At = at, Node = node, Reason = reason });

        public JobInfo ToInfo() => new()
        {
            Id = Id,
            Name = Name,
            State = State,
            Queue = Queue,
            Priority = job.Priority,
            Payload = job.Payload,
            CreatedAt = createdAt,
            ScheduledAt = ScheduledAt,
            RetryAt = RetryAt,
            Attempt = Attempt,
            LeaseOwner = LeaseOwner,
            LeaseExpiresAt = LeaseExpiresAt,
            ParentId = job.ParentId,
            TraceParent = job.TraceParent,
            TraceState = job.TraceState,
            Parameters = Parameters,
        };
    }
}
