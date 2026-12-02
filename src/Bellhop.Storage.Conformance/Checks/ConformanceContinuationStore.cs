using Bellhop.Jobs;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A <see cref="ConformanceStore"/> seen as the continuation checks' <see cref="ContinuationStore"/>. A job is put into
/// Unroutable by creating it and rewriting its state, and moved there through MarkUnroutableJobsAsync by passing time.
/// The view owns the store and disposes it.
/// </summary>
internal sealed class ConformanceContinuationStore(ConformanceStore conformance) : ContinuationStore
{
    /// <summary>The store under test, for what a check needs beyond the view.</summary>
    public ConformanceStore Conformance => conformance;

    public override IJobStore Store => conformance.Store;

    public override async Task<JobId> InsertUnroutableAsync(NewJob job)
    {
        var id = (await Store.CreateJobAsync(job, Client, Ct)).JobId;
        await conformance.SetJobStateAsync(id, JobState.Unroutable, Ct);
        return id;
    }

    public override Task ExpireLeaseAsync(JobId id) => conformance.ExpireLeaseAsync(id, Ct);

    public override Task AgeAsync(JobId id, TimeSpan age) => conformance.AgeAsync(id, age, Ct);

    // Two minutes outlast both the minute the job may wait and the minute after which a silent node counts as gone, so no live
    // node lists its name.
    public override async Task MakeUnroutableAsync(JobId id)
    {
        await conformance.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);
        var minute = TimeSpan.FromMinutes(1);
        var marked = await Store.MarkUnroutableJobsAsync(minute, minute, 100, "sweeper", Ct);
        marked.Select(job => job.Id).Should().Equal([id], "job {0} is the only enqueued job", id);
    }

    public override Task PassTimeAsync(TimeSpan time) => conformance.PassTimeAsync(time, Ct);

    public override Task<IReadOnlyList<JobInfo>> AllJobsAsync() => conformance.ReadAllJobsAsync(Ct);

    public override ValueTask DisposeAsync() => conformance.DisposeAsync();
}
