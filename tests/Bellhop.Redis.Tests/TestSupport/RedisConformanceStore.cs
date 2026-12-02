using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The Redis store under the conformance suite, as far as this preview goes: a store under the scope's prefix, migrated
/// when it is created, with other nodes and namespaces on the same prefix. What needs the job lifecycle layout, which
/// the store does not write yet, throws <see cref="NotSupportedException"/>; the stores are the scope's to dispose.
/// </summary>
internal sealed class RedisConformanceStore : ConformanceStore
{
    private const string NoLifecycle = "The Redis store does not write jobs yet, so the conformance adapter cannot ";

    private readonly RedisTestScope _scope;
    private readonly RedisJobStore _store;

    private RedisConformanceStore(RedisTestScope scope, RedisJobStore store)
    {
        _scope = scope;
        _store = store;
    }

    public override IJobStore Store => _store;

    /// <summary>The store keeps times in whole microseconds.</summary>
    public override TimeSpan TimeResolution => TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond);

    public static async Task<RedisConformanceStore> CreateAsync(RedisTestScope scope)
    {
        var store = scope.CreateStore();
        await store.MigrateAsync(TestContext.Current.CancellationToken);
        return new RedisConformanceStore(scope, store);
    }

    public override Task<IJobStore> OpenNodeAsync(CancellationToken ct) => Task.FromResult<IJobStore>(_scope.CreateStore());

    public override Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct) =>
        Task.FromResult<IJobStore>(_scope.CreateStore(namespaceName));

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct) =>
        throw new NotSupportedException(NoLifecycle + "pass the time of its jobs.");

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct) =>
        throw new NotSupportedException(NoLifecycle + "set a job's state.");

    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct) =>
        throw new NotSupportedException(NoLifecycle + "set a job's creation time.");

    public override Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct) =>
        throw new NotSupportedException(NoLifecycle + "remove occurrences.");

    /// <summary>No job, read from the keys: a job hash of the default namespace would mean the store wrote a job, which it cannot yet.</summary>
    public override async Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        var jobs = (await _scope.KeysAsync()).Where(k => k.StartsWith(_store.Keys.Namespace("job:").ToString(), StringComparison.Ordinal)).ToList();
        return jobs.Count == 0
            ? []
            : throw new NotSupportedException(NoLifecycle + $"read the jobs it finds under the prefix: {string.Join(", ", jobs)}.");
    }
}
