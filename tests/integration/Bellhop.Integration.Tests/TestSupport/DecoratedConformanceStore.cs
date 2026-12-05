using System.Collections.Concurrent;
using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A conformance store whose every store, the default namespace's, another node's or another namespace's, is the decorator
/// made of the inner store's. Every other member is the inner store's own, but the ClockStepBack it is given.
/// </summary>
/// <remarks>
/// One inner store always gets the same decorator, so the nodes of a race check that share a store share its decorator's
/// state too.
/// </remarks>
internal sealed class DecoratedConformanceStore(
    ConformanceStore inner, Func<IJobStore, IJobStore> decorate, TimeSpan? clockStepBack = null) : ConformanceStore
{
    private readonly ConcurrentDictionary<IJobStore, IJobStore> _decorated = new(ReferenceEqualityComparer.Instance);

    public override IJobStore Store => Decorated(inner.Store);

    public override TimeSpan TimeResolution => inner.TimeResolution;

    public override TimeSpan ClockStepBack => clockStepBack ?? inner.ClockStepBack;

    public override async Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct) =>
        Decorated(await inner.ForNamespaceAsync(namespaceName, ct));

    public override async Task<IJobStore> OpenNodeAsync(CancellationToken ct) => Decorated(await inner.OpenNodeAsync(ct));

    public override Task<DbTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct) => inner.PassTimeAsync(time, ct);

    public override Task FreezeTimeAsync(CancellationToken ct) => inner.FreezeTimeAsync(ct);

    public override Task ExpireLeaseAsync(JobId id, CancellationToken ct) => inner.ExpireLeaseAsync(id, ct);

    public override Task AgeAsync(JobId id, TimeSpan age, CancellationToken ct) => inner.AgeAsync(id, age, ct);

    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct) => inner.SetJobStateAsync(id, state, ct);

    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct) =>
        inner.SetJobCreatedAtAsync(id, createdAt, ct);

    public override Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct) => inner.RemoveOccurrencesAsync(recurringName, ct);

    public override Task SettleAsync(CancellationToken ct) => inner.SettleAsync(ct);

    public override Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct) => inner.ReadAllJobsAsync(ct);

    protected override async ValueTask DisposeAsyncCore()
    {
        await inner.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    private IJobStore Decorated(IJobStore store) => _decorated.GetOrAdd(store, decorate);
}
