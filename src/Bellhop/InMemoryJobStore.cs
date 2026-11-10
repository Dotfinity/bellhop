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
/// ids included. Nothing depends on hash order, random numbers or the real clock.
/// </para>
/// <para>
/// Job ids are a per-instance counter written as 19 digits, so their ordinal order is the order the jobs were created
/// in. It reports none of the optional <see cref="StoreCapabilities"/>.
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
    private readonly Dictionary<JobId, JobInfo> _jobs = [];

    // Scheduled jobs by scheduledAt and failed jobs by retryAt: exactly the jobs promotion can move.
    private readonly SortedSet<(DateTimeOffset Due, JobId Id)> _due = new(ByDueTime);
    private long _lastId;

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
    public Task<JobId> CreateJobAsync(NewJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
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
            return Task.FromResult(Insert(job, state, now, scheduledAt, retryAt: null));
        }
    }

    /// <inheritdoc/>
    public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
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
                _jobs[entry.Id] = new JobInfo
                {
                    Id = job.Id,
                    Name = job.Name,
                    State = JobState.Enqueued,
                    Queue = job.Queue,
                    Priority = job.Priority,
                    Payload = job.Payload,
                    CreatedAt = job.CreatedAt,
                    ScheduledAt = job.ScheduledAt,
                };
                promoted.Add(entry.Id);
            }

            return Task.FromResult<IReadOnlyList<JobId>>(promoted);
        }
    }

    /// <summary>
    /// Writes a job in any state directly, for tests that need a state no operation produces yet, such as a failed job
    /// waiting for its retry. Scheduled and failed jobs become due at <paramref name="scheduledAt"/> and
    /// <paramref name="retryAt"/>.
    /// </summary>
    internal JobId InsertForTest(NewJob job, JobState state, DateTimeOffset? scheduledAt = null, DateTimeOffset? retryAt = null)
    {
        lock (_gate)
        {
            return Insert(job, state, Now(), scheduledAt?.ToUniversalTime(), retryAt?.ToUniversalTime());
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

    private JobId Insert(NewJob job, JobState state, DateTimeOffset now, DateTimeOffset? scheduledAt, DateTimeOffset? retryAt)
    {
        var id = new JobId((++_lastId).ToString("D19", CultureInfo.InvariantCulture));
        _jobs.Add(id, new JobInfo
        {
            Id = id,
            Name = job.Name,
            State = state,
            Queue = job.Queue,
            Priority = job.Priority,
            Payload = job.Payload,
            CreatedAt = now,
            ScheduledAt = scheduledAt,
            RetryAt = retryAt,
        });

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

        return id;
    }

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }
}
