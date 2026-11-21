using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The in-memory store under the continuation checks. Its clock is a manual one, so ending a lease and ageing a job
/// both move the store's time on, for every job it holds.
/// </summary>
internal sealed class MemoryContinuationStore : ContinuationStore
{
    public MemoryContinuationStore() => Memory = new InMemoryJobStore(Clock);

    public ManualClock Clock { get; } = new(JobNode.Start);

    public InMemoryJobStore Memory { get; }

    public override IJobStore Store => Memory;

    public override Task<JobId> InsertUnroutableAsync(NewJob job) => Task.FromResult(Memory.InsertForTest(job, JobState.Unroutable));

    public override Task ExpireLeaseAsync(JobId id)
    {
        var expires = Memory.Job(id).LeaseExpiresAt ?? throw new InvalidOperationException($"Job {id} holds no lease.");
        if (Clock.Now <= expires)
        {
            Clock.Now = expires.AddSeconds(1);
        }

        return Task.CompletedTask;
    }

    public override Task AgeAsync(JobId id, TimeSpan age)
    {
        var finishedAt = Memory.History(id)[^1].At;
        if (Clock.Now < finishedAt + age)
        {
            Clock.Now = finishedAt + age;
        }

        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
