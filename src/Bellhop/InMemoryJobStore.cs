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
/// Deterministic: the same calls in the same order, with the provider at the same times, give the same results.
/// Nothing depends on hash order, random numbers or the real clock.
/// </para>
/// <para>
/// Every call completes synchronously under one lock, so each is atomic and calls from several threads are safe.
/// </para>
/// </remarks>
public sealed class InMemoryJobStore : IJobStore
{
    private static readonly Comparer<JobId> ByValue =
        Comparer<JobId>.Create((x, y) => string.CompareOrdinal(x.Value, y.Value));

    private const int SchemaVersion = 1;

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<(string Index, string Value), SortedSet<JobId>> _index = [];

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
        return Task.FromResult(_timeProvider.GetUtcNow().ToUniversalTime());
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

    private static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }
}
