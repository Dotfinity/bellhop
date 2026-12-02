using Bellhop.Jobs;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A <see cref="ConformanceStore"/> seen as the jobs-list checks' <see cref="QueryStore"/>. A job is created through the
/// store, then given the creation time a check asks for and, for a state no single call ends in, that state. The view
/// owns the store and disposes it.
/// </summary>
internal sealed class ConformanceQueryStore(ConformanceStore conformance) : QueryStore
{
    /// <summary>The store under test, for what a check needs beyond the view.</summary>
    public ConformanceStore Conformance => conformance;

    public override IJobStore Store => conformance.Store;

    public override Task<IReadOnlyList<JobInfo>> AllJobsAsync() => conformance.ReadAllJobsAsync(Ct);

    public override Task PassTimeAsync(TimeSpan time) => conformance.PassTimeAsync(time, Ct);

    public override ValueTask DisposeAsync() => conformance.DisposeAsync();

    protected override async Task<JobId> CreateAtAsync(NewJob job, DateTimeOffset createdAt)
    {
        var id = (await Store.CreateJobAsync(job, "client", Ct)).JobId;
        await conformance.SetJobCreatedAtAsync(id, createdAt, Ct);
        return id;
    }

    protected override async Task<JobId> InsertAsync(NewJob job, JobState state, DateTimeOffset createdAt)
    {
        var id = await CreateAtAsync(job, createdAt);
        await conformance.SetJobStateAsync(id, state, Ct);
        return id;
    }
}
