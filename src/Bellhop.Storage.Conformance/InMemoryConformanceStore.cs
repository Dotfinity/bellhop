using Bellhop.Jobs;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Storage.Conformance;

/// <summary>
/// The in-memory store under the conformance suite, and the example of a <see cref="ConformanceStore"/> for store
/// authors. Its clock is a fake one that only <see cref="PassTimeAsync"/> moves, exactly, for every namespace at once, so
/// it never steps back and keeps every default the base class gives.
/// </summary>
public sealed class InMemoryConformanceStore : ConformanceStore
{
    /// <summary>Creates an empty in-memory store on a fake clock.</summary>
    public InMemoryConformanceStore() => Store = new InMemoryJobStore(Clock);

    /// <summary>The store's clock, which starts at the suite's start time and moves only when a test moves it.</summary>
    public FakeTimeProvider Clock { get; } = new(ConformanceTime.Start);

    /// <inheritdoc/>
    public override InMemoryJobStore Store { get; }

    /// <inheritdoc/>
    public override Task<IJobStore> ForNamespaceAsync(string namespaceName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IJobStore>(Store.ForNamespace(namespaceName));
    }

    /// <inheritdoc/>
    public override Task PassTimeAsync(TimeSpan time, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Clock.Advance(time);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task SetJobStateAsync(JobId id, JobState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Store.SetStateForTest(id, state) ? Task.CompletedTask : throw new InvalidOperationException($"The store has no job {id}.");
    }

    /// <inheritdoc/>
    public override Task SetJobCreatedAtAsync(JobId id, DateTimeOffset createdAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Store.SetCreatedAtForTest(id, createdAt) ? Task.CompletedTask : throw new InvalidOperationException($"The store has no job {id}.");
    }

    /// <inheritdoc/>
    public override Task RemoveOccurrencesAsync(string recurringName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Store.RemoveOccurrencesForTest(recurringName)
            ? Task.CompletedTask
            : throw new InvalidOperationException($"The recurring job {recurringName} has no occurrences.");
    }

    /// <inheritdoc/>
    public override Task<IReadOnlyList<JobInfo>> ReadAllJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Store.ListJobs());
    }
}
