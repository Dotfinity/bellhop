using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>The in-memory store under the jobs-list checks; a job's creation time is the manual clock's at its creation.</summary>
internal sealed class MemoryQueryStore : QueryStore
{
    private readonly InMemoryJobStore _memory;

    public MemoryQueryStore() => _memory = new InMemoryJobStore(Clock);

    /// <summary>The store's clock, which each creation sets to the job's creation time.</summary>
    public ManualClock Clock { get; } = new(JobNode.Start);

    public override IJobStore Store => _memory;

    public override Task<IReadOnlyList<JobInfo>> AllJobsAsync() => Task.FromResult(_memory.ListJobs());

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected override async Task<JobId> CreateAtAsync(NewJob job, DateTimeOffset createdAt)
    {
        Clock.Now = createdAt;
        return (await _memory.CreateJobAsync(job, "client", Ct)).JobId;
    }

    protected override Task<JobId> InsertAsync(NewJob job, JobState state, DateTimeOffset createdAt)
    {
        Clock.Now = createdAt;
        return Task.FromResult(_memory.InsertForTest(job, state));
    }
}
